using System.Net.WebSockets;
using System.Text.Json;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed class GatewaySession(Guid warehouseId)
{
    private readonly Lock _gate = new();
    private WebSocket? _socket;
    private PendingCommand? _pending;
    private bool _stopped;

    public Guid WarehouseId { get; } = warehouseId;

    public bool IsOnline
    {
        get
        {
            lock (_gate)
                return _socket is { State: WebSocketState.Open };
        }
    }

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                socket.Abort();
                return;
            }

            _socket = socket;
        }

        try
        {
            var buffer = new byte[GatewayProtocol.MaxReplySize + 1];
            while (await ReadReplyAsync(socket, buffer, ct) is { } reply)
            {
                lock (_gate)
                {
                    if (_pending is not { } pending || !reply.IsValidFor(pending.Command) ||
                        !pending.Reply.TrySetResult(reply))
                        return;
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (WebSocketException)
        {
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || socket.State == WebSocketState.Aborted)
        {
        }
        finally
        {
            Stop();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _socket?.Abort();
            _socket = null;
            _pending?.Reply.TrySetResult(null);
        }
    }

    public async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteAsync(
        GatewayCommand command, Func<WebSocket, CancellationToken, Task>? sendBody, CancellationToken ct)
    {
        WebSocket socket;
        var pending = new PendingCommand(command);
        lock (_gate)
        {
            if (_socket is not { State: WebSocketState.Open } openSocket)
                return (null, Offline());
            if (_pending is not null)
                return (null, AppProblems.Conflict(ErrorCode.WarehouseGatewayBusy, "The gateway is processing a command."));

            socket = openSocket;
            _pending = pending;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(command.TimeoutMs);
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(command, command.GetType(), GatewayProtocol.Json);
            await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            if (sendBody is not null)
                await sendBody(socket, timeout.Token);

            var reply = await pending.Reply.Task.WaitAsync(timeout.Token);
            return reply switch
            {
                null => (null, Disconnected()),
                { Type: "error" } => (null, AppProblems.Root(StatusCodes.Status502BadGateway,
                    ErrorCode.WarehouseGatewayTransportError, "The gateway could not complete the command.",
                    new Dictionary<string, object> { ["gatewayCode"] = reply.Code! })),
                _ => (reply, null),
            };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Stop();
            ct.ThrowIfCancellationRequested();
            return (null, AppProblems.Root(StatusCodes.Status504GatewayTimeout,
                ErrorCode.WarehouseGatewayTimeout, "The gateway did not complete the command in time."));
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            Stop();
            ct.ThrowIfCancellationRequested();
            return (null, Disconnected());
        }
        catch
        {
            Stop();
            throw;
        }
        finally
        {
            lock (_gate)
                _pending = null;
        }
    }

    public static AppProblemDetails Offline() => AppProblems.Root(StatusCodes.Status503ServiceUnavailable,
        ErrorCode.WarehouseGatewayOffline, "The gateway is offline.");

    private static AppProblemDetails Disconnected() => AppProblems.Root(StatusCodes.Status502BadGateway,
        ErrorCode.WarehouseGatewayDisconnected, "The gateway connection closed before the command completed.");

    private static async Task<GatewayReply?> ReadReplyAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (received.MessageType != WebSocketMessageType.Text)
                return null;

            length += received.Count;
            if (length > GatewayProtocol.MaxReplySize)
                return null;
            if (received.EndOfMessage)
                return JsonSerializer.Deserialize<GatewayReply>(buffer.AsSpan(0, length), GatewayProtocol.Json);
        }
    }

    private sealed record PendingCommand(GatewayCommand Command)
    {
        public TaskCompletionSource<GatewayReply?> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
