using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Observability;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

public sealed class WarehouseGatewayCommands(GatewaySessions sessions, ILogger<WarehouseGatewayCommands> logger)
{
    public const int MaxFileSize = Services.PrintGCodeService.MaxFileSizeBytes;
    private const int PrinterPort = 8898;
    private const bool LevelingBeforePrint = false;

    internal bool IsOnline(Guid warehouseId, Guid id) => sessions.Find(warehouseId, id)?.IsOnline == true;

    public Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> GetPrinterDetailsAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, CancellationToken ct, bool backgroundProbe = false) =>
        SendPrinterJsonAsync(warehouseId, id, request, "/detail", new { request.SerialNumber, request.CheckCode }, ct,
            backgroundProbe: backgroundProbe);

    public Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> StartPrintAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, string fileName, CancellationToken ct) =>
        SendPrinterJsonAsync(warehouseId, id, request, "/printGcode",
            new { request.SerialNumber, request.CheckCode, fileName, levelingBeforePrint = LevelingBeforePrint }, ct, fileName);

    private Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> SendPrinterJsonAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, string path, object body, CancellationToken ct,
        string? fileName = null, bool backgroundProbe = false)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, GatewayProtocol.Json);
        var command = new GatewayHttpCommand(Guid.NewGuid(), backgroundProbe ? 4000 : 10000, request.Ip, PrinterPort, "POST", path,
            new Dictionary<string, string> { ["Content-Type"] = "application/json" }, payload.Length)
            { PrinterSerial = request.SerialNumber };
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Gateway request {GatewayRequestId} JSON: {PrinterRequest}", command.RequestId,
                JsonSerializer.Serialize(new
                {
                    SerialNumber = Redact(request.SerialNumber, request.CheckCode),
                    fileName,
                    levelingBeforePrint = fileName is null ? (bool?)null : LevelingBeforePrint,
                }, GatewayProtocol.Json));
        return ExecuteHttpAsync(warehouseId, id, command,
            (socket, token) => SendChunkAsync(socket, payload, token).AsTask(), request.CheckCode, ct, backgroundProbe);
    }

    public Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> UploadAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, IFormFile file, CancellationToken ct) =>
        UploadAsync(warehouseId, id, request, file.FileName, file.Length, file.OpenReadStream, ct);

    public async Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> UploadAsync(
        Guid warehouseId, Guid id, GatewayPrinterRequest request, string fileName, long fileLength,
        Func<Stream> openStream, CancellationToken ct)
    {
        if (fileLength is <= 0 or > MaxFileSize)
            return (null, AppProblems.UnprocessableEntity("file", ErrorCode.ValidationError,
                "The G-code file must contain between 1 byte and 100 MiB."));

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
            ["fileSize"] = fileLength.ToString(CultureInfo.InvariantCulture),
            ["printNow"] = "false",
            ["levelingBeforePrint"] = "false",
        };
        var command = new GatewayHttpCommand(Guid.NewGuid(), 900000, request.Ip, PrinterPort, "POST", "/uploadGcode",
            headers, prefix.Length + fileLength + suffix.Length) { PrinterSerial = request.SerialNumber };

        logger.LogInformation("Gateway upload {GatewayRequestId} for serial {PrinterSerialNumber}: {FileName}, {FileBytes} bytes",
            command.RequestId, Redact(request.SerialNumber, request.CheckCode), fileName, fileLength);

        return await ExecuteHttpAsync(warehouseId, id, command, async (socket, token) =>
        {
            await using var stream = openStream();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await SendChunkAsync(socket, prefix, token);
            var buffer = new byte[GatewayProtocol.ChunkSize];
            for (var remaining = fileLength; remaining > 0;)
            {
                var chunk = buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining));
                await stream.ReadExactlyAsync(chunk, token);
                hash.AppendData(chunk.Span);
                await SendChunkAsync(socket, chunk, token);
                remaining -= chunk.Length;
            }
            await SendChunkAsync(socket, suffix, token);
            logger.LogInformation("Gateway upload {GatewayRequestId} streamed with SHA-256 {FileSha256}",
                command.RequestId, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }, request.CheckCode, ct, upload: new GatewayUploadBody(prefix, suffix, fileLength, openStream));
    }

    public async Task<(GatewayDatagram[]? Result, AppProblemDetails? Error)> DiscoverAsync(
        Guid warehouseId, Guid id, CancellationToken ct)
    {
        var command = new GatewayDiscoveryCommand(Guid.NewGuid(), TimeoutMs: 20000, Port: 48899, Payload: [0],
            WaitMs: 15000);
        var (reply, error) = await ExecuteAsync(warehouseId, id, command, null, null, ct);
        if (reply?.Datagrams is { } datagrams)
            logger.LogDebug("Gateway discovery {GatewayRequestId} received {@GatewayResponders}", command.RequestId,
                datagrams.Select(datagram => new { datagram.Ip, datagram.Port, Bytes = datagram.Payload.Length }).ToArray());
        return (reply?.Datagrams, error);
    }

    private async Task<(GatewayHttpResult? Result, AppProblemDetails? Error)> ExecuteHttpAsync(
        Guid warehouseId, Guid id, GatewayHttpCommand command, Func<WebSocket, CancellationToken, Task> sendBody,
        string checkCode, CancellationToken ct, bool backgroundProbe = false, GatewayUploadBody? upload = null)
    {
        if (!GatewayProtocol.IsPrivateIpv4(command.Ip))
            return (null, AppProblems.UnprocessableEntity("ip", ErrorCode.InvalidFormat,
                "The printer address must be a private IPv4 address in dotted-decimal notation."));
        var (reply, error) = await ExecuteAsync(warehouseId, id, command, sendBody, checkCode, ct, backgroundProbe, upload);
        return reply is null ? (null, error) : (new GatewayHttpResult(reply.StatusCode!.Value, reply.Headers!, reply.Body!), null);
    }

    private async Task<(GatewayReply? Reply, AppProblemDetails? Error)> ExecuteAsync(
        Guid warehouseId, Guid id, GatewayCommand command, Func<WebSocket, CancellationToken, Task>? sendBody,
        string? checkCode, CancellationToken ct, bool backgroundProbe = false, GatewayUploadBody? uploadBody = null)
    {
        var session = sessions.Find(warehouseId, id);
        if (session?.ExtendedUpload != true && command is GatewayHttpCommand { TimeoutMs: > 180000 } upload)
            command = upload with { TimeoutMs = 180000 };

        using var activity = AppTelemetry.Source.StartActivity("warehouse_gateway.command", ActivityKind.Client);
        activity?.SetTag("gateway.id", id);
        activity?.SetTag("gateway.request_id", command.RequestId);
        activity?.SetTag("gateway.command", command.Type);
        var http = command as GatewayHttpCommand;
        var started = Stopwatch.GetTimestamp();
        logger.LogDebug("Gateway request {GatewayRequestId} via {GatewayId} at warehouse {WarehouseId}: {GatewayCommand} {Method} {Path} to {PrinterIp}:{Port}, {RequestBytes} bytes, timeout {TimeoutMs} ms",
            command.RequestId, id, warehouseId, command.Type, http?.Method, http?.Path, http?.Ip,
            http?.Port ?? (command as GatewayDiscoveryCommand)?.Port, http?.BodyLength, command.TimeoutMs);
        GatewayReply? reply;
        AppProblemDetails? error;
        try
        {
            (reply, error) = session is not null
                ? await session.ExecuteAsync(command, sendBody, ct, backgroundProbe, uploadBody)
                : (null, GatewaySession.Offline());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogDebug("Gateway request {GatewayRequestId} canceled after {TotalMs} ms", command.RequestId,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        var (printerCode, responseJson) = ReadDiagnostics(reply?.Body, checkCode, logger.IsEnabled(LogLevel.Debug));
        var failed = error is not null || reply?.StatusCode is >= 400 || printerCode is not null and not 0;
        if (failed)
            activity?.SetStatus(ActivityStatusCode.Error);
        var rootError = error?.Errors.GetValueOrDefault("root")?.FirstOrDefault();
        object? gatewayCode = null;
        rootError?.Args?.TryGetValue("gatewayCode", out gatewayCode);
        var logLevel = failed && !(backgroundProbe && rootError?.Code == ErrorCode.WarehouseGatewayBusy)
            ? LogLevel.Warning : LogLevel.Debug;
        logger.Log(logLevel,
            "Gateway request {GatewayRequestId} via {GatewayId} at warehouse {WarehouseId} completed in {TotalMs} ms: HTTP {PrinterHttpStatus}, code {PrinterCode}, {ResponseBytes} bytes, WMS {WmsStatus} ({WmsCode}), gateway code {GatewayCode}",
            command.RequestId, id, warehouseId, Stopwatch.GetElapsedTime(started).TotalMilliseconds, reply?.StatusCode,
            printerCode, reply?.Body?.Length, error?.Status, rootError?.Code, Redact(gatewayCode as string, checkCode));
        if (responseJson is not null)
            logger.LogDebug("Gateway request {GatewayRequestId} response JSON: {PrinterResponse}", command.RequestId, responseJson);
        return (reply, error);
    }

    private static (int? Code, string? Json) ReadDiagnostics(byte[]? body, string? checkCode, bool includeJson)
    {
        if (body is not { Length: > 0 })
            return (null, null);

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, null);
            int? code = root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number) ? number : null;
            if (!includeJson)
                return (code, null);

            var telemetry = new Dictionary<string, object?>();
            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.Object)
                foreach (var field in DetailLogFields)
                    if (detail.TryGetProperty(field, out var item) &&
                        item.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                        telemetry.Add(field, item.ValueKind == JsonValueKind.String ? Redact(item.GetString(), checkCode) : item);
            return (code, JsonSerializer.Serialize(new { code, detail = telemetry }, GatewayProtocol.Json));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? Redact(string? value, string? secret) => !string.IsNullOrEmpty(secret)
        ? value?.Replace(secret, "[redacted]", StringComparison.Ordinal)
        : value;

    private static readonly string[] DetailLogFields =
    [
        "name", "firmwareVersion", "status", "printFileName", "printLayer", "targetPrintLayer", "errorCode",
        "printProgress", "printDuration", "estimatedTime", "rightTemp", "rightTargetTemp", "leftTemp",
        "leftTargetTemp", "platTemp", "platTargetTemp", "nozzleModel", "currentPrintSpeed", "printSpeedAdjust",
        "rightFilamentType", "estimatedRightLen", "estimatedRightWeight", "remainingDiskSpace", "doorStatus",
        "coolingFanSpeed", "chamberFanSpeed", "chamberTemp", "chamberTargetTemp", "lightStatus", "pid",
    ];

    private static ValueTask SendChunkAsync(WebSocket socket, ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        socket.SendAsync(chunk, WebSocketMessageType.Binary, true, ct);
}
