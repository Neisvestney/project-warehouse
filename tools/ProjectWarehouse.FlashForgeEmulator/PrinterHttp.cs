using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

internal static class PrinterHttp
{
    public const long MaxFileBytes = 100 * 1024 * 1024;

    public static async Task<IResult> HandleAsync(Printer printer, string operation, HttpContext context)
    {
        if (operation is not ("detail" or "printGcode" or "control" or "uploadGcode" or "stats"))
            return Results.NotFound();

        var ct = context.RequestAborted;
        if (printer.Options.ResponseDelayMs > 0)
            await Task.Delay(printer.Options.ResponseDelayMs, ct);

        if (operation == "uploadGcode")
            return await UploadAsync(printer, context, ct);

        try
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct);
            var body = document.RootElement;
            if (Authenticate(printer, ReadString(body, "serialNumber"), ReadString(body, "checkCode")) is { } failure)
                return failure;

            switch (operation)
            {
                case "detail":
                    return Results.Json(new { code = 0, message = "Success", detail = printer.Detail() });
                case "stats":
                    return Results.Json(printer.Statistics());
                case "control":
                    var payload = ReadProperty(body, "payload");
                    printer.Control(ReadString(payload, "cmd"), ReadString(ReadProperty(payload, "args"), "action"));
                    return Reply(0, "Success");
                default:
                    if (ReadProperty(body, "levelingBeforePrint").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return InvalidParameters();
                    return Start(printer, context, ReadString(body, "fileName"));
            }
        }
        catch (JsonException)
        {
            return InvalidParameters();
        }
    }

    private static async Task<IResult> UploadAsync(Printer printer, HttpContext context, CancellationToken ct)
    {
        var request = context.Request;
        if (Authenticate(printer, request.Headers["serialNumber"].FirstOrDefault(),
                request.Headers["checkCode"].FirstOrDefault()) is { } failure)
            return failure;

        if (!long.TryParse(request.Headers["fileSize"], NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
            length is <= 0 or > MaxFileBytes ||
            !bool.TryParse(request.Headers["printNow"], out var printNow) ||
            !bool.TryParse(request.Headers["levelingBeforePrint"], out _) ||
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 128 } boundary)
            return InvalidParameters();

        var receivedAt = Stopwatch.GetTimestamp();
        var shouldFail = printer.ShouldFailUpload();
        var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = MaxFileBytes };
        try
        {
            var section = await reader.ReadNextSectionAsync(ct);
            if (section is null || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                !disposition.IsFileDisposition() || HeaderUtilities.RemoveQuotes(disposition.Name) != "gcodeFile" ||
                HeaderUtilities.RemoveQuotes(disposition.FileName).Value is not { Length: > 0 } fileName)
                return InvalidParameters();

            var (bytes, sha256) = await ReadFileAsync(section.Body, printer.Options.UploadBytesPerSecond, receivedAt, ct);
            if (bytes != length || await reader.ReadNextSectionAsync(ct) is not null)
                return InvalidParameters();

            if (shouldFail)
            {
                context.Abort();
                return Results.Empty;
            }

            printer.Receive(fileName, bytes, sha256, Stopwatch.GetElapsedTime(receivedAt));
            return printNow
                ? Start(printer, context, fileName)
                : Reply(0, "Success");
        }
        catch (Exception error) when (error is IOException or InvalidDataException && !ct.IsCancellationRequested)
        {
            return InvalidParameters();
        }
    }

    private static async Task<(long Bytes, string Sha256)> ReadFileAsync(Stream body, int rate, long receivedAt,
        CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var bytes = 0L;
        try
        {
            int count;
            while ((count = await body.ReadAsync(buffer.AsMemory(0, 4096), ct)) > 0)
            {
                hash.AppendData(buffer.AsSpan(0, count));
                bytes += count;
                if (rate > 0)
                {
                    var wait = TimeSpan.FromSeconds(bytes / (double)rate) - Stopwatch.GetElapsedTime(receivedAt);
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, ct);
                }
            }

            return (bytes, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IResult Start(Printer printer, HttpContext context, string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return InvalidParameters();

        var (code, dropResponse) = printer.Start(fileName);
        if (dropResponse)
        {
            context.Abort();
            return Results.Empty;
        }

        return code switch
        {
            2 => Reply(code, "Printer is Busy."),
            3 => Reply(code, "File does not exist."),
            _ => Reply(0, "Success"),
        };
    }

    private static IResult? Authenticate(Printer printer, string? serial, string? checkCode)
    {
        if (serial is null || checkCode is null)
            return InvalidParameters();
        if (printer.Matches(serial, checkCode))
            return null;

        return Reply(1, serial != printer.Options.SerialNumber ? "SN is different" : "Access code is different");
    }

    private static JsonElement ReadProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static string? ReadString(JsonElement element, string property) =>
        ReadProperty(element, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IResult InvalidParameters() => Reply(-1, "Parameters is error");

    private static IResult Reply(int code, string message) => Results.Json(new { code, message });
}
