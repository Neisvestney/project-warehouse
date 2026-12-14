using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed class GatewaySession(Guid warehouseId, bool extendedUpload, ILogger logger,
    Func<ValueTask>? onOperationChanged = null)
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _commandSlot = new(1);
    private WebSocket? _socket;
    private PendingCommand? _pending;
    private bool _stopped;

    public Guid WarehouseId { get; } = warehouseId;
    public bool ExtendedUpload { get; } = extendedUpload;
    public DateTime? ConnectedAt { get; private set; }
    public DateTime? DisconnectedAt { get; private set; }

    public bool IsOnline
    {
        get
        {
            lock (_gate)
                return _socket is { State: WebSocketState.Open };
        }
    }

    public (DateTime? ConnectedAt, WarehouseGatewayOperation? Operation) ReadStatus()
    {
        lock (_gate)
        {
            if (_socket is not { State: WebSocketState.Open })
                return (null, null);
            return (ConnectedAt, _pending?.Command switch
            {
                GatewayDiscoveryCommand => WarehouseGatewayOperation.DiscoverPrinters,
                GatewayHttpCommand { Path: "/detail" } => WarehouseGatewayOperation.ReadPrinterStatus,
                GatewayHttpCommand { Path: "/uploadGcode" } => WarehouseGatewayOperation.UploadFile,
                GatewayHttpCommand { Path: "/printGcode" } => WarehouseGatewayOperation.StartPrint,
                not null => WarehouseGatewayOperation.ExecuteCommand,
                null => null,
            });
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
            ConnectedAt = DateTime.UtcNow;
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
                    {
                        logger.LogWarning("Unexpected gateway reply {GatewayReplyId} for {GatewayRequestId}",
                            reply.RequestId, _pending?.Command.RequestId);
                        return;
                    }
                }
            }
        }
        catch (JsonException)
        {
            logger.LogWarning("Gateway sent an invalid JSON reply");
        }
        catch (WebSocketException ex)
        {
            logger.LogWarning(ex, "Gateway WebSocket receive failed");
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
            if (_socket is { } socket)
            {
                DisconnectedAt = DateTime.UtcNow;
                socket.Abort();
                _socket = null;
            }
            _pending?.Reply.TrySetResult(null);
        }
    }

    public async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteAsync(
        GatewayCommand command, Func<WebSocket, CancellationToken, Task>? sendBody, CancellationToken ct,
        bool backgroundProbe = false)
    {
        var queuedAt = Stopwatch.GetTimestamp();
        var wait = backgroundProbe ? TimeSpan.Zero : TimeSpan.FromSeconds(15);
        if (!await _commandSlot.WaitAsync(wait, ct))
        {
            if (!backgroundProbe)
                logger.LogWarning("Gateway request {GatewayRequestId} timed out waiting for the command slot after {QueueMs} ms",
                    command.RequestId, Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
            return (null, AppProblems.Conflict(ErrorCode.WarehouseGatewayBusy, "The gateway is processing a command."));
        }

        try
        {
            logger.LogDebug("Gateway request {GatewayRequestId} acquired command slot after {QueueMs} ms",
                command.RequestId, Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
            return await ExecuteCommandAsync(command, sendBody, ct, backgroundProbe);
        }
        finally
        {
            _commandSlot.Release();
        }
    }

    private async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteCommandAsync(
        GatewayCommand command, Func<WebSocket, CancellationToken, Task>? sendBody, CancellationToken ct,
        bool backgroundProbe)
    {
        WebSocket socket;
        var pending = new PendingCommand(command);
        lock (_gate)
        {
            if (_socket is not { State: WebSocketState.Open } openSocket)
                return (null, Offline());
            socket = openSocket;
            _pending = pending;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Give the gateway time to report its own printer timeout before closing the session.
        timeout.CancelAfter(command.TimeoutMs + (backgroundProbe ? 2000 : 0));
        var stage = "send command";
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (onOperationChanged is not null)
                await onOperationChanged();
            var json = JsonSerializer.SerializeToUtf8Bytes(command, command.GetType(), GatewayProtocol.Json);
            await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            stage = "send body";
            if (sendBody is not null)
                await sendBody(socket, timeout.Token);

            stage = "receive reply";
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
            logger.LogWarning("Gateway request {GatewayRequestId} interrupted at {GatewayStage}; caller canceled: {CallerCanceled}",
                command.RequestId, stage, ct.IsCancellationRequested);
            Stop();
            ct.ThrowIfCancellationRequested();
            return (null, AppProblems.Root(StatusCodes.Status504GatewayTimeout,
                ErrorCode.WarehouseGatewayTimeout, "The gateway did not complete the command in time."));
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning("Gateway request {GatewayRequestId} disconnected at {GatewayStage} ({ExceptionType})",
                command.RequestId, stage, ex.GetType().Name);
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
            if (IsOnline && onOperationChanged is not null)
                await onOperationChanged();
            logger.LogDebug("Gateway request {GatewayRequestId} ended at {GatewayStage} after {ExecutionMs} ms",
                command.RequestId, stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    public static AppProblemDetails Offline() => AppProblems.Root(StatusCodes.Status503ServiceUnavailable,
        ErrorCode.WarehouseGatewayOffline, "The gateway is offline.");

    private static AppProblemDetails Disconnected() => AppProblems.Root(StatusCodes.Status502BadGateway,
        ErrorCode.WarehouseGatewayDisconnected, "The gateway connection closed before the command completed.");

    private async Task<GatewayReply?> ReadReplyAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (received.MessageType != WebSocketMessageType.Text)
            {
                logger.LogDebug("Gateway reply ended with WebSocket message type {MessageType}", received.MessageType);
                return null;
            }

            length += received.Count;
            if (length > GatewayProtocol.MaxReplySize)
            {
                logger.LogWarning("Gateway reply exceeded the limit of {ReplyLimit} bytes", GatewayProtocol.MaxReplySize);
                return null;
            }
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
