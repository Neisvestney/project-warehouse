using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed class GatewaySession(Guid warehouseId, Guid gatewayId, bool extendedUpload, ILogger logger, GatewayTraceCache traces,
    Func<ValueTask>? onOperationChanged = null, bool pullUpload = false, GatewayPrinterReservations? printers = null)
{
    private readonly GatewayPrinterReservations _printers = printers ?? new();
    private Task? _reconnected;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _sendSlot = new(1);
    private readonly CancellationTokenSource _closed = new();
    private readonly GatewayTelemetry _telemetry = new(warehouseId, gatewayId, logger, traces);
    private readonly Dictionary<Guid, PendingCommand> _pending = [];
    private TaskCompletionSource _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocket? _socket;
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
            var command = _pending.Values.FirstOrDefault(pending => pending.Transfer is not null)?.Command ??
                _pending.Values.FirstOrDefault()?.Command;
            return (ConnectedAt, command switch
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

            _reconnected = _printers.Connected(gatewayId);
            _socket = socket;
            ConnectedAt = DateTime.UtcNow;
        }

        try
        {
            var buffer = new byte[GatewayProtocol.MaxReplySize + 1];
            while (await ReadMessageAsync(socket, buffer, ct) is { } length)
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
                var message = document.RootElement;
                if (message.ValueKind == JsonValueKind.Object &&
                    message.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.ValueEquals("telemetry"u8))
                {
                    if (length <= GatewayTelemetry.MaxBatchBytes)
                        _telemetry.Receive(message);
                    continue;
                }

                if (message.Deserialize<GatewayReply>(GatewayProtocol.Json) is not { } reply)
                    return;

                lock (_gate)
                {
                    if (!_pending.TryGetValue(reply.RequestId, out var pending) || !reply.IsValidFor(pending.Command) ||
                        !pending.Reply.TrySetResult(reply))
                    {
                        logger.LogWarning("Unexpected gateway reply {GatewayReplyId}", reply.RequestId);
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
            foreach (var pending in _pending.Values)
                pending.Reply.TrySetResult(null);
            SignalSlotsChanged();
        }
        _ = _closed.CancelAsync();
    }

    public async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteAsync(
        GatewayCommand command, Func<WebSocket, CancellationToken, Task>? sendBody, CancellationToken ct,
        bool backgroundProbe = false, GatewayUploadBody? upload = null)
    {
        var queuedAt = Stopwatch.GetTimestamp();
        var wait = TimeSpan.FromSeconds(15);
        while (true)
        {
            PendingCommand? pending = null;
            WebSocket socket;
            Task changed;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_socket is not { State: WebSocketState.Open } openSocket)
                    return (null, Offline());
                socket = openSocket;
                var parallel = _pending.Count == 1 && command is GatewayHttpCommand { Path: "/detail" } status &&
                    _pending.Values.Single() is { Transfer: not null, Command: GatewayHttpCommand active } &&
                    status.Ip != active.Ip;
                changed = _slotsChanged.Task;
                if (_pending.Count == 0 || parallel)
                {
                    if (command is GatewayHttpCommand http && _printers.ReserveOrWait(warehouseId, http) is { } busy)
                        changed = Task.WhenAny(changed, busy);
                    else
                    {
                        pending = new PendingCommand(command, parallel);
                        _pending.Add(command.RequestId, pending);
                    }
                }
            }

            if (pending is not null)
            {
                logger.LogDebug("Gateway request {GatewayRequestId} acquired command slot after {QueueMs} ms",
                    command.RequestId, Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
                try
                {
                    var result = await ExecuteCommandAsync(socket, pending, sendBody, pullUpload ? upload : null, ct);
                    ct.ThrowIfCancellationRequested();
                    return result;
                }
                finally
                {
                    lock (_gate)
                    {
                        _pending.Remove(command.RequestId);
                        if (command is GatewayHttpCommand http)
                        {
                            if (pending.Dispatched && (!pending.Reply.Task.IsCompletedSuccessfully ||
                                pending.Reply.Task.Result is null))
                                _ = _printers.ReleaseAfterDisconnectAsync(warehouseId, http.Ip, http.PrinterSerial,
                                    http.TimeoutMs, _reconnected!);
                            else
                                _printers.Release(warehouseId, http);
                        }
                        SignalSlotsChanged();
                    }
                    if (IsOnline && onOperationChanged is not null)
                        await onOperationChanged();
                }
            }

            if (backgroundProbe)
                break;
            try
            {
                var remaining = wait - Stopwatch.GetElapsedTime(queuedAt);
                if (remaining <= TimeSpan.Zero)
                    break;
                await changed.WaitAsync(remaining, ct);
            }
            catch (TimeoutException)
            {
                break;
            }
        }

        if (!backgroundProbe)
            logger.LogWarning("Gateway request {GatewayRequestId} timed out waiting for the command slot after {QueueMs} ms",
                command.RequestId, Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
        return (null, AppProblems.Conflict(ErrorCode.WarehouseGatewayBusy, "The gateway is processing a command."));
    }

    public async Task<bool> WriteTransferAsync(Guid requestId, HttpContext context)
    {
        PullTransfer transfer;
        lock (_gate)
        {
            if (_socket is not { State: WebSocketState.Open } ||
                !_pending.TryGetValue(requestId, out var pending) || pending.Reply.Task.IsCompleted ||
                pending.Transfer is not { Claimed: false } available || available.Stop.IsCancellationRequested)
                return false;
            available.Claimed = true;
            transfer = available;
        }

        var completed = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, transfer.Stop);
        try
        {
            context.Response.ContentType = transfer.ContentType;
            context.Response.ContentLength = transfer.Stream.Length;
            context.Response.Headers.CacheControl = "no-store, no-transform";
            if (context.Features.Get<IHttpsCompressionFeature>() is { } compression)
                compression.Mode = HttpsCompressionMode.DoNotCompress;
            await transfer.Stream.CopyToAsync(context.Response.Body, stop.Token);
            completed = true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (IOException ex)
        {
            logger.LogDebug(ex, "Gateway transfer {GatewayRequestId} ended before the body was sent", requestId);
            context.Abort();
        }
        finally
        {
            transfer.Completed.TrySetResult(completed);
        }
        return true;
    }

    private async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteCommandAsync(
        WebSocket socket, PendingCommand pending, Func<WebSocket, CancellationToken, Task>? sendBody,
        GatewayUploadBody? upload, CancellationToken ct)
    {
        var command = pending.Command;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token,
            pending.Parallel ? CancellationToken.None : ct);
        // The server deadline starts before the gateway receives the command.
        timeout.CancelAfter(command.TimeoutMs + 2000);
        var stage = "send command";
        var started = Stopwatch.GetTimestamp();
        FileStream? staged = null;
        try
        {
            if (onOperationChanged is not null)
                await onOperationChanged();
            if (upload is not null && command is GatewayHttpCommand http)
            {
                stage = "stage body";
                var (stream, sha256) = await upload.StageAsync(timeout.Token);
                staged = stream;
                command = http with { BodySha256 = sha256 };
            }
            if (Activity.Current is { IdFormat: ActivityIdFormat.W3C, Id: { } traceParent } activity)
            {
                command = command with { TraceParent = traceParent };
                traces.Remember(gatewayId, traceParent, activity.Context);
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(command, command.GetType(), GatewayProtocol.Json);
            stage = "send command";
            await _sendSlot.WaitAsync(timeout.Token);
            try
            {
                if (ct.IsCancellationRequested && pending.Parallel)
                    return (null, null);
                if (staged is not null && command is GatewayHttpCommand pull)
                {
                    lock (_gate)
                    {
                        if (_stopped)
                            return (null, Disconnected());
                        pending.Transfer = new PullTransfer(staged, pull.Headers["Content-Type"], timeout.Token);
                        SignalSlotsChanged();
                    }
                }
                pending.Dispatched = true;
                await socket.SendAsync(json.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
                stage = "send body";
                if (sendBody is not null && staged is null)
                    await sendBody(socket, timeout.Token);
            }
            finally
            {
                _sendSlot.Release();
            }

            stage = "receive reply";
            var reply = await pending.Reply.Task.WaitAsync(timeout.Token);
            if (reply is { Type: "http.result", StatusCode: >= 200 and < 300 } && pending.Transfer is { } transfer &&
                (!transfer.Claimed || !await transfer.Completed.Task.WaitAsync(timeout.Token)))
                return (null, AppProblems.Root(StatusCodes.Status502BadGateway, ErrorCode.WarehouseGatewayTransportError,
                    "The gateway did not receive the upload body."));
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
            if (!pending.Dispatched && command is GatewayHttpCommand { Path: "/printGcode" })
            {
                ct.ThrowIfCancellationRequested();
                return (null, _closed.IsCancellationRequested ? Offline() :
                    AppProblems.Conflict(ErrorCode.WarehouseGatewayBusy, "The gateway did not become available in time."));
            }
            if (_closed.IsCancellationRequested)
                return (null, Disconnected());
            logger.LogWarning("Gateway request {GatewayRequestId} interrupted at {GatewayStage}; caller canceled: {CallerCanceled}",
                command.RequestId, stage, ct.IsCancellationRequested);
            if (pending.Dispatched)
                Stop();
            ct.ThrowIfCancellationRequested();
            return (null, AppProblems.Root(StatusCodes.Status504GatewayTimeout,
                ErrorCode.WarehouseGatewayTimeout, "The gateway did not complete the command in time."));
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning("Gateway request {GatewayRequestId} disconnected at {GatewayStage} ({ExceptionType})",
                command.RequestId, stage, ex.GetType().Name);
            if (pending.Dispatched)
                Stop();
            ct.ThrowIfCancellationRequested();
            return (null, !pending.Dispatched && command is GatewayHttpCommand { Path: "/printGcode" }
                ? Offline() : Disconnected());
        }
        catch
        {
            if (pending.Dispatched)
                Stop();
            throw;
        }
        finally
        {
            PullTransfer? transfer;
            lock (_gate)
            {
                transfer = pending.Transfer is { Claimed: true } claimed ? claimed : null;
                pending.Transfer = null;
            }
            if (transfer is not null && !transfer.Completed.Task.IsCompleted)
            {
                await timeout.CancelAsync();
                await transfer.Completed.Task;
            }
            if (staged is not null)
                await staged.DisposeAsync();
            logger.LogDebug("Gateway request {GatewayRequestId} ended at {GatewayStage} after {ExecutionMs} ms",
                command.RequestId, stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private void SignalSlotsChanged()
    {
        _slotsChanged.TrySetResult();
        _slotsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static AppProblemDetails Offline() => AppProblems.Root(StatusCodes.Status503ServiceUnavailable,
        ErrorCode.WarehouseGatewayOffline, "The gateway is offline.");

    private static AppProblemDetails Disconnected() => AppProblems.Root(StatusCodes.Status502BadGateway,
        ErrorCode.WarehouseGatewayDisconnected, "The gateway connection closed before the command completed.");

    private async Task<int?> ReadMessageAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (received.MessageType != WebSocketMessageType.Text)
            {
                logger.LogDebug("Gateway received WebSocket message type {MessageType}", received.MessageType);
                return null;
            }

            length += received.Count;
            if (length > GatewayProtocol.MaxReplySize)
            {
                logger.LogWarning("Gateway reply exceeded the limit of {ReplyLimit} bytes", GatewayProtocol.MaxReplySize);
                return null;
            }
            if (received.EndOfMessage)
                return length;
        }
    }

    private sealed record PendingCommand(GatewayCommand Command, bool Parallel)
    {
        public bool Dispatched { get; set; }
        public PullTransfer? Transfer { get; set; }
        public TaskCompletionSource<GatewayReply?> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PullTransfer(FileStream Stream, string ContentType, CancellationToken Stop)
    {
        public bool Claimed { get; set; }
        public TaskCompletionSource<bool> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
