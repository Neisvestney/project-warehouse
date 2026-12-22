using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using Xunit;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public sealed class GatewaySessionTests
{
    [Fact]
    public async Task PrinterReservationsExcludeMatchingAddressOrSerialAcrossGatewaySessions()
    {
        var printers = new GatewayPrinterReservations();
        var warehouse = Guid.NewGuid();
        var command = new GatewayHttpCommand(Guid.NewGuid(), 5000, "192.168.1.1", 8898, "POST", "/detail", [], 1)
            { PrinterSerial = "SN1" };
        Assert.Null(printers.ReserveOrWait(warehouse, command));
        var sameIp = printers.ReserveOrWait(warehouse, command with { PrinterSerial = "SN2" });
        var moved = command with { Ip = "192.168.1.2", PrinterSerial = " sn1 " };
        Assert.NotNull(sameIp);
        Assert.Same(sameIp, printers.ReserveOrWait(warehouse, moved));
        Assert.False(sameIp.IsCompleted);
        Assert.Null(printers.ReserveOrWait(Guid.NewGuid(), command));
        var gateway = Guid.NewGuid();
        var delayedRelease = printers.ReleaseAfterDisconnectAsync(warehouse, command.Ip, command.PrinterSerial,
            command.TimeoutMs, printers.Connected(gateway));
        printers.Connected(Guid.NewGuid());
        Assert.False(delayedRelease.IsCompleted);
        Assert.Same(sameIp, printers.ReserveOrWait(warehouse, moved));
        printers.Connected(gateway);
        await delayedRelease;
        Assert.True(sameIp.IsCompletedSuccessfully);
        Assert.Null(printers.ReserveOrWait(warehouse, moved));
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, true, false)]
    [InlineData(0, false, false)]
    public async Task DiscoveryValidatesFragmentedReplyAndRequestId(int extraBytes, bool matchingId, bool succeeds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var deviceSocket = WebSocket.CreateFromStream(client.GetStream(), false, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);
        using var serverSocket = WebSocket.CreateFromStream(server.GetStream(), true, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);

        using var traces = new GatewayTraceCache();
        var logger = new RecordingLogger();
        var session = new GatewaySession(Guid.NewGuid(), Guid.NewGuid(), extendedUpload: false, logger, traces);
        var receive = session.RunAsync(serverSocket, ct);
        var (connectedAt, initialOperation) = session.ReadStatus();
        Assert.NotNull(connectedAt);
        Assert.Null(initialOperation);
        try
        {
            var command = new GatewayDiscoveryCommand(Guid.NewGuid(), 5000, 48899, [0], 1500);
            using var activity = new Activity("test-command").SetIdFormat(ActivityIdFormat.W3C).Start();
            var operation = session.ExecuteAsync(command, null, ct);
            var commandBytes = new byte[1024];
            var sent = await deviceSocket.ReceiveAsync(commandBytes.AsMemory(), ct);
            Assert.True(sent.EndOfMessage);
            using var json = JsonDocument.Parse(commandBytes.AsMemory(0, sent.Count));
            Assert.Equal("udp.discover", json.RootElement.GetProperty("type").GetString());
            Assert.Equal(command.RequestId, json.RootElement.GetProperty("requestId").GetGuid());
            Assert.Equal(activity.Id, json.RootElement.GetProperty("traceparent").GetString());
            activity.Stop();
            Assert.Equal((connectedAt, (WarehouseGatewayOperation?)WarehouseGatewayOperation.DiscoverPrinters),
                session.ReadStatus());

            var next = command with { RequestId = Guid.NewGuid(), TimeoutMs = 100 };
            var probe = await session.ExecuteAsync(next, null, ct, backgroundProbe: true);
            Assert.Equal(ErrorCode.WarehouseGatewayBusy, Assert.Single(probe.Error!.Errors["root"]).Code);
            var queued = session.ExecuteAsync(next, null, ct);
            Assert.False(queued.IsCompleted);

            const string sample = """{"type":"telemetry","dropped":0,"events":[{"kind":"sample","ms":1234,"rssi":-42}]}""";
            await deviceSocket.SendAsync(Encoding.UTF8.GetBytes(sample).AsMemory(), WebSocketMessageType.Text, true, ct);
            await deviceSocket.SendAsync(Encoding.UTF8.GetBytes(sample.PadRight(GatewayTelemetry.MaxBatchBytes + 1)).AsMemory(),
                WebSocketMessageType.Text, true, ct);

            var replyId = matchingId ? command.RequestId : Guid.NewGuid();
            var reply = $"{{\"type\":\"udp.result\",\"requestId\":\"{replyId}\",\"datagrams\":[]}}";
            var fragment = Encoding.UTF8.GetBytes(reply.PadRight(GatewayProtocol.MaxReplySize));
            await deviceSocket.SendAsync(fragment.AsMemory(), WebSocketMessageType.Text, false, ct);
            await deviceSocket.SendAsync(fragment.AsMemory(fragment.Length - extraBytes), WebSocketMessageType.Text, true, ct);

            var (result, error) = await operation;
            if (succeeds)
            {
                Assert.Null(error);
                Assert.Empty(result!.Datagrams!);

                var nextMessage = await deviceSocket.ReceiveAsync(commandBytes.AsMemory(), ct);
                using var nextJson = JsonDocument.Parse(commandBytes.AsMemory(0, nextMessage.Count));
                Assert.Equal(next.RequestId, nextJson.RootElement.GetProperty("requestId").GetGuid());
                Assert.Equal(next.TimeoutMs, nextJson.RootElement.GetProperty("timeoutMs").GetInt32());
                Assert.False(nextJson.RootElement.TryGetProperty("traceparent", out _));
                var delayed = $$"""{"type":"telemetry","dropped":0,"events":[{"kind":"progress","bytes":512000,"rateBps":102400,"traceparent":"{{activity.Id}}"},{"kind":"upload","ok":1,"traceparent":"{{activity.Id}}"}]}""";
                await deviceSocket.SendAsync(Encoding.UTF8.GetBytes(delayed).AsMemory(), WebSocketMessageType.Text, true, ct);
                await Task.Delay(TimeSpan.FromMilliseconds(next.TimeoutMs + 150), ct);
                var nextReply = $"{{\"type\":\"udp.result\",\"requestId\":\"{next.RequestId}\",\"datagrams\":[]}}";
                await deviceSocket.SendAsync(Encoding.UTF8.GetBytes(nextReply).AsMemory(), WebSocketMessageType.Text, true, ct);
                Assert.Null((await queued).Error);
                Assert.Equal((connectedAt, (WarehouseGatewayOperation?)null), session.ReadStatus());

                var upload = Assert.Single(logger.Events, item => Equals(item["GatewayTelemetryKind"], "upload"));
                Assert.Equal(activity.TraceId.ToHexString(), upload["GatewayCommandTraceId"]);
                Assert.Equal(activity.SpanId.ToHexString(), upload["GatewayCommandSpanId"]);
                Assert.Equal(true, upload["OperationOk"]);
                Assert.Null(upload["TransferRateBps"]);

                var progress = Assert.Single(logger.Events, item => Equals(item["GatewayTelemetryKind"], "progress"));
                Assert.Equal(512000L, progress["TransferBytes"]);
                Assert.Equal(102400L, progress["TransferRateBps"]);
                Assert.Equal(activity.TraceId.ToHexString(), progress["GatewayCommandTraceId"]);
            }
            else
            {
                Assert.Null(result);
                Assert.Equal(ErrorCode.WarehouseGatewayDisconnected, Assert.Single(error!.Errors["root"]).Code);
                Assert.Equal(ErrorCode.WarehouseGatewayOffline, Assert.Single((await queued).Error!.Errors["root"]).Code);
            }
            var sampleEvent = Assert.Single(logger.Events, item => Equals(item["GatewayTelemetryKind"], "sample"));
            Assert.Equal(1234L, sampleEvent["UptimeMs"]);
            Assert.Equal(-42L, sampleEvent["Rssi"]);
        }
        finally
        {
            session.Stop();
            await receive;
        }
        Assert.Equal((null, null), session.ReadStatus());
        Assert.True(session.DisconnectedAt >= connectedAt);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UploadUsesNegotiatedTransportAndRoutesConcurrentStatus(bool pullUpload, bool cancelUpload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var deviceSocket = WebSocket.CreateFromStream(client.GetStream(), false, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);
        using var serverSocket = WebSocket.CreateFromStream(server.GetStream(), true, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);
        using var traces = new GatewayTraceCache();
        using var statusCaller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var uploadCaller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new GatewaySession(Guid.NewGuid(), Guid.NewGuid(), false, NullLogger.Instance, traces,
            pullUpload: pullUpload);
        var receive = session.RunAsync(serverSocket, ct);
        var command = new GatewayHttpCommand(Guid.NewGuid(), 5000, "192.168.1.1", 8898, "POST", "/uploadGcode",
            new() { ["Content-Type"] = "multipart/form-data; boundary=example" }, 3) { PrinterSerial = "SN1" };
        var payload = new byte[] { 1, 2, 3 };
        var opens = 0;
        var body = new GatewayUploadBody([1], [3], 1, () =>
        {
            opens++;
            return new MemoryStream([2]);
        });
        var context = new DefaultHttpContext { RequestAborted = ct };
        await using var destination = new MemoryStream();
        context.Response.Body = destination;
        try
        {
            var uploading = session.ExecuteAsync(command, (socket, token) => SendBodyAsync(socket, payload, token),
                uploadCaller.Token, upload: body);
            var buffer = new byte[1024];
            var receiving = deviceSocket.ReceiveAsync(buffer.AsMemory(), ct).AsTask();
            if (await Task.WhenAny(uploading, receiving) == uploading)
                Assert.Null((await uploading).Error);
            var frame = await receiving;
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
            Assert.Equal(command.RequestId, json.RootElement.GetProperty("requestId").GetGuid());
            Assert.Equal(pullUpload, json.RootElement.TryGetProperty("bodySha256", out var sha256));

            var status = command with { RequestId = Guid.NewGuid(), Path = "/detail", BodyLength = 1, Headers = [] };
            await AssertBusy(status);
            if (pullUpload)
            {
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), sha256.GetString());
                Assert.False(await session.WriteTransferAsync(Guid.NewGuid(), context));
                await AssertBusy(status with { Ip = "192.168.1.2", PrinterSerial = "sn1" });
                var otherStatus = status with { RequestId = Guid.NewGuid(), Ip = "192.168.1.2", PrinterSerial = "SN2" };
                var reading = session.ExecuteAsync(otherStatus, (socket, token) => SendBodyAsync(socket, [4], token),
                    statusCaller.Token, backgroundProbe: true);
                frame = await deviceSocket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                using var statusJson = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
                Assert.Equal(otherStatus.RequestId, statusJson.RootElement.GetProperty("requestId").GetGuid());
                frame = await deviceSocket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
                Assert.Equal(new byte[] { 4 }, buffer[..frame.Count]);
                await AssertBusy(otherStatus with { RequestId = Guid.NewGuid(), Ip = "192.168.1.3" });

                statusCaller.Cancel();
                await SendReplyAsync(otherStatus.RequestId);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
                Assert.True(session.IsOnline);
                Assert.False(uploading.IsCompleted);

                if (cancelUpload)
                {
                    await using var waiting = new BlockedTransferStream();
                    context.Response.Body = waiting;
                    var transferring = session.WriteTransferAsync(command.RequestId, context);
                    await waiting.Writing.Task.WaitAsync(ct);
                    Assert.False(await session.WriteTransferAsync(command.RequestId, context));
                    uploadCaller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => uploading);
                    Assert.True(await transferring);
                    Assert.False(session.IsOnline);
                    Assert.False(await session.WriteTransferAsync(command.RequestId, context));
                    return;
                }

                Assert.True(await session.WriteTransferAsync(command.RequestId, context));
                Assert.Equal(command.BodyLength, context.Response.ContentLength);
                Assert.Equal(command.Headers["Content-Type"], context.Response.ContentType);
                Assert.Equal("no-store, no-transform", context.Response.Headers.CacheControl.ToString());
                Assert.Equal(payload, destination.ToArray());
                Assert.Equal(1, opens);
            }
            else
            {
                frame = await deviceSocket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
                Assert.Equal(payload, buffer[..frame.Count]);
                Assert.Equal(0, opens);
                await AssertBusy(status with { Ip = "192.168.1.2" });
            }
            Assert.False(await session.WriteTransferAsync(command.RequestId, context));
            var waitingStatus = session.ExecuteAsync(status,
                (socket, token) => SendBodyAsync(socket, [5], token), ct);
            Assert.False(waitingStatus.IsCompleted);
            await SendReplyAsync(command.RequestId);
            Assert.Null((await uploading).Error);
            frame = await deviceSocket.ReceiveAsync(buffer.AsMemory(), ct);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            using var queuedJson = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
            Assert.Equal(status.RequestId, queuedJson.RootElement.GetProperty("requestId").GetGuid());
            frame = await deviceSocket.ReceiveAsync(buffer.AsMemory(), ct);
            Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);
            Assert.Equal(new byte[] { 5 }, buffer[..frame.Count]);
            await SendReplyAsync(status.RequestId);
            Assert.Null((await waitingStatus).Error);
            Assert.False(await session.WriteTransferAsync(command.RequestId, context));
        }
        finally
        {
            session.Stop();
            await receive;
        }

        async Task AssertBusy(GatewayHttpCommand probe)
        {
            var (_, error) = await session.ExecuteAsync(probe, null, ct, backgroundProbe: true);
            Assert.Equal(ErrorCode.WarehouseGatewayBusy, Assert.Single(error!.Errors["root"]).Code);
        }

        Task SendReplyAsync(Guid id)
        {
            var response = $$"""{"type":"http.result","requestId":"{{id}}","statusCode":200,"headers":{},"body":""}""";
            return deviceSocket.SendAsync(Encoding.UTF8.GetBytes(response).AsMemory(), WebSocketMessageType.Text, true, ct)
                .AsTask();
        }
    }

    private static Task SendBodyAsync(WebSocket socket, byte[] payload, CancellationToken ct) =>
        socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Binary, true, ct).AsTask();

    [Theory]
    [InlineData(true, ErrorCode.WarehouseGatewayOffline)]
    [InlineData(false, ErrorCode.WarehouseGatewayDisconnected)]
    public async Task StartDisconnectDistinguishesUnsentCommandFromLostReply(bool beforeSend, ErrorCode expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var socket = WebSocket.CreateFromStream(server.GetStream(), true, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);
        using var traces = new GatewayTraceCache();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new GatewaySession(Guid.NewGuid(), Guid.NewGuid(), false, NullLogger.Instance, traces, async () =>
        {
            sending.TrySetResult();
            if (beforeSend)
                await resume.Task.WaitAsync(ct);
        });
        var receive = session.RunAsync(socket, ct);
        try
        {
            var start = new GatewayHttpCommand(Guid.NewGuid(), 5000, "192.168.1.1", 8898, "POST", "/printGcode", [], 1);
            var operation = session.ExecuteAsync(start, null, ct);
            await sending.Task.WaitAsync(ct);
            if (!beforeSend)
                Assert.True(await client.GetStream().ReadAsync(new byte[1024], ct) > 0);
            session.Stop();
            resume.TrySetResult();
            var (_, error) = await operation.WaitAsync(ct);
            Assert.Equal(expected, Assert.Single(error!.Errors["root"]).Code);
        }
        finally
        {
            session.Stop();
            await receive;
        }
    }

    [Fact]
    public async Task GatewayDisconnectCancelsStaging()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        using var socket = WebSocket.CreateFromStream(server.GetStream(), true, GatewayProtocol.Subprotocol,
            Timeout.InfiniteTimeSpan);
        using var traces = new GatewayTraceCache();
        var session = new GatewaySession(Guid.NewGuid(), Guid.NewGuid(), false, NullLogger.Instance, traces,
            pullUpload: true);
        var receive = session.RunAsync(socket, ct);
        var upload = new GatewayHttpCommand(Guid.NewGuid(), 5000, "192.168.1.1", 8898, "POST", "/uploadGcode", [], 1);
        await using var waiting = new BlockedTransferStream();
        try
        {
            var uploading = session.ExecuteAsync(upload, null, ct,
                upload: new GatewayUploadBody([], [], 1, () => waiting));
            if (await Task.WhenAny(uploading, waiting.Reading.Task) == uploading)
                Assert.Null((await uploading).Error);
            await waiting.Reading.Task.WaitAsync(ct);
            session.Stop();
            var (_, error) = await uploading.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Equal(ErrorCode.WarehouseGatewayDisconnected, Assert.Single(error!.Errors["root"]).Code);
        }
        finally
        {
            session.Stop();
            await receive;
        }
    }

    private sealed class BlockedTransferStream : MemoryStream
    {
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<Dictionary<string, object?>> Events { get; } = new();

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> fields &&
                fields.Any(field => field.Key == "GatewayTelemetryKind"))
                Events.Enqueue(fields.ToDictionary());
        }
    }
}
