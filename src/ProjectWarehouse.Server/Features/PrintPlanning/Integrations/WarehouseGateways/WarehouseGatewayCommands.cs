using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

public sealed class WarehouseGatewayCommands(GatewaySessions sessions)
{
    public const int MaxFileSize = 32 * 1024 * 1024;
    private const int PrinterPort = 8898;

    public Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> GetPrinterDetailsAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { request.SerialNumber, request.CheckCode }, GatewayProtocol.Json);
        var command = new GatewayHttpCommand(Guid.NewGuid(), 10000, request.Ip, PrinterPort, "POST", "/detail",
            new Dictionary<string, string> { ["Content-Type"] = "application/json" }, payload.Length);

        return ExecuteHttpAsync(warehouseId, id, command,
            (socket, token) => SendChunkAsync(socket, payload, token).AsTask(), ct);
    }

    public async Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> UploadAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, IFormFile file, CancellationToken ct)
    {
        if (file.Length is <= 0 or > MaxFileSize)
            return (null, AppProblems.UnprocessableEntity("file", ErrorCode.ValidationError,
                "The G-code file must contain between 1 byte and 32 MiB."));

        var fileName = file.FileName;
        if (fileName.Length is <= 6 or > 100 || !fileName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) ||
            !fileName.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'))
            return (null, AppProblems.UnprocessableEntity("file", ErrorCode.InvalidFormat,
                "Use a .gcode file name with ASCII letters, digits, dots, hyphens or underscores."));

        var boundary = Guid.NewGuid().ToString("N");
        var prefix = Encoding.ASCII.GetBytes($"--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"gcodeFile\"; filename=\"{fileName}\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        var suffix = Encoding.ASCII.GetBytes($"\r\n--{boundary}--\r\n");
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = $"multipart/form-data; boundary={boundary}",
            ["serialNumber"] = request.SerialNumber,
            ["checkCode"] = request.CheckCode,
            ["fileSize"] = file.Length.ToString(CultureInfo.InvariantCulture),
            ["printNow"] = "false",
            ["levelingBeforePrint"] = "false",
        };
        var command = new GatewayHttpCommand(Guid.NewGuid(), 180000, request.Ip, PrinterPort, "POST", "/uploadGcode",
            headers, prefix.Length + file.Length + suffix.Length);

        return await ExecuteHttpAsync(warehouseId, id, command, async (socket, token) =>
        {
            await using var stream = file.OpenReadStream();
            await SendChunkAsync(socket, prefix, token);
            var buffer = new byte[GatewayProtocol.ChunkSize];
            for (var remaining = file.Length; remaining > 0;)
            {
                var chunk = buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining));
                await stream.ReadExactlyAsync(chunk, token);
                await SendChunkAsync(socket, chunk, token);
                remaining -= chunk.Length;
            }
            await SendChunkAsync(socket, suffix, token);
        }, ct);
    }

    public async Task<(GatewayDatagram[]? Result, AppProblemDetails? Error)> DiscoverAsync(
        Guid warehouseId, Guid id, CancellationToken ct)
    {
        if (sessions.Find(warehouseId, id) is not { } session)
            return (null, GatewaySession.Offline());

        var command = new GatewayDiscoveryCommand(Guid.NewGuid(), 5000, 48899, [0], 1500);
        var (reply, error) = await session.ExecuteAsync(command, null, ct);
        return (reply?.Datagrams, error);
    }

    private async Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> ExecuteHttpAsync(
        Guid warehouseId, Guid id, GatewayHttpCommand command, Func<WebSocket, CancellationToken, Task> sendBody,
        CancellationToken ct)
    {
        if (!GatewayProtocol.IsPrivateIpv4(command.Ip))
            return (null, AppProblems.UnprocessableEntity("ip", ErrorCode.InvalidFormat,
                "The printer address must be a private IPv4 address in dotted-decimal notation."));
        if (sessions.Find(warehouseId, id) is not { } session)
            return (null, GatewaySession.Offline());

        var (reply, error) = await session.ExecuteAsync(command, sendBody, ct);
        return reply is null ? (null, error) : (new GatewayHttpResult(reply.StatusCode!.Value, reply.Headers!, reply.Body!), null);
    }

    private static ValueTask SendChunkAsync(WebSocket socket, ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        socket.SendAsync(chunk, WebSocketMessageType.Binary, true, ct);
}
