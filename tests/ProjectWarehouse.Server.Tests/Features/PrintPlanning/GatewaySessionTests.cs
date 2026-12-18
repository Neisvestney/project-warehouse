using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using Xunit;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public sealed class GatewaySessionTests
{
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

        var session = new GatewaySession(Guid.NewGuid(), extendedUpload: false, NullLogger.Instance);
        var receive = session.RunAsync(serverSocket, ct);
        var (connectedAt, initialOperation) = session.ReadStatus();
        Assert.NotNull(connectedAt);
        Assert.Null(initialOperation);
        try
        {
            var command = new GatewayDiscoveryCommand(Guid.NewGuid(), 5000, 48899, [0], 1500);
            var operation = session.ExecuteAsync(command, null, ct);
            var commandBytes = new byte[1024];
            var sent = await deviceSocket.ReceiveAsync(commandBytes.AsMemory(), ct);
            Assert.True(sent.EndOfMessage);
            using var json = JsonDocument.Parse(commandBytes.AsMemory(0, sent.Count));
            Assert.Equal("udp.discover", json.RootElement.GetProperty("type").GetString());
            Assert.Equal(command.RequestId, json.RootElement.GetProperty("requestId").GetGuid());
            Assert.Equal((connectedAt, (WarehouseGatewayOperation?)WarehouseGatewayOperation.DiscoverPrinters),
                session.ReadStatus());

            var next = command with { RequestId = Guid.NewGuid(), TimeoutMs = 100 };
            var probe = await session.ExecuteAsync(next, null, ct, backgroundProbe: true);
            Assert.Equal(ErrorCode.WarehouseGatewayBusy, Assert.Single(probe.Error!.Errors["root"]).Code);
            var queued = session.ExecuteAsync(next, null, ct);
            Assert.False(queued.IsCompleted);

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
                await Task.Delay(TimeSpan.FromMilliseconds(next.TimeoutMs + 150), ct);
                var nextReply = $"{{\"type\":\"udp.result\",\"requestId\":\"{next.RequestId}\",\"datagrams\":[]}}";
                await deviceSocket.SendAsync(Encoding.UTF8.GetBytes(nextReply).AsMemory(), WebSocketMessageType.Text, true, ct);
                Assert.Null((await queued).Error);
                Assert.Equal((connectedAt, (WarehouseGatewayOperation?)null), session.ReadStatus());
            }
            else
            {
                Assert.Null(result);
                Assert.Equal(ErrorCode.WarehouseGatewayDisconnected, Assert.Single(error!.Errors["root"]).Code);
                Assert.Equal(ErrorCode.WarehouseGatewayOffline, Assert.Single((await queued).Error!.Errors["root"]).Code);
            }
        }
        finally
        {
            session.Stop();
            await receive;
        }
        Assert.Equal((null, null), session.ReadStatus());
        Assert.True(session.DisconnectedAt >= connectedAt);
    }
}
