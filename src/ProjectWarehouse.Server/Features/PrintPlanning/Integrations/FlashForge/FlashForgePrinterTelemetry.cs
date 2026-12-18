using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Realtime;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgePrinterTelemetry(ApplicationDbContext db, WarehouseGatewayCommands gateway,
    FlashForgeCredentials credentials, IRealtimeNotifier notifier)
{
    public async Task<Observation?> ProbeAsync(Printer printer, CancellationToken ct)
    {
        if (printer.GatewayId is not { } gatewayId)
            return new(printer, DateTime.UtcNow, PrinterConnectionStatus.GatewayOffline);
        if (credentials.Read(printer) is not { } request)
            return new(printer, DateTime.UtcNow, PrinterConnectionStatus.PrinterUnavailable);

        var (response, error) = await gateway.GetPrinterDetailsAsync(printer.WarehouseId, gatewayId, request, ct,
            backgroundProbe: true);
        var now = DateTime.UtcNow;
        var code = error?.Errors.GetValueOrDefault("root")?.FirstOrDefault()?.Code;
        if (code == ErrorCode.WarehouseGatewayBusy)
            return null;
        if (code is ErrorCode.WarehouseGatewayOffline or ErrorCode.WarehouseGatewayDisconnected)
            return new(printer, now, PrinterConnectionStatus.GatewayOffline);
        if (ReadDetail(response) is not { } detail)
            return new(printer, now, PrinterConnectionStatus.PrinterUnavailable);

        var activity = detail is { Status: "printing", PrintLayer: 0, PrintDuration: 0 }
            ? "preparing" : detail.Status;
        var fileName = activity is "preparing" or "printing" or "pausing" or "pause" or "canceling" or
            "completed" or "cancel" or "error" ? detail.PrintFileName : null;
        return new(printer, now, PrinterConnectionStatus.Online, detail, Redact(activity, request.CheckCode),
            Redact(fileName, request.CheckCode), FileHash(printer, fileName));
    }

    public async Task<bool> SaveAsync(Observation observation, CancellationToken ct)
    {
        if (observation.Connection == PrinterConnectionStatus.GatewayOffline)
            return false;
        var observed = observation.Printer;
        var changed = await db.PrintPrinters.Where(printer => printer.Id == observed.Id &&
                printer.WarehouseId == observed.WarehouseId && printer.Type == observed.Type &&
                printer.GatewayId == observed.GatewayId && printer.Ip == observed.Ip &&
                printer.SerialNumber == observed.SerialNumber && printer.ProtectedCheckCode == observed.ProtectedCheckCode &&
                (printer.StatusObservedAt == null || printer.StatusObservedAt < observation.ObservedAt))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(printer => printer.ReadyUntil, printer =>
                    observation.Activity == "ready" ? printer.ReadyUntil : null)
                .SetProperty(printer => printer.StatusObservedAt, observation.ObservedAt)
                .SetProperty(printer => printer.ObservedConnection, observation.Connection)
                .SetProperty(printer => printer.ObservedActivity, observation.Activity)
                .SetProperty(printer => printer.ObservedFileName, observation.FileName)
                .SetProperty(printer => printer.ObservedFileHash, observation.FileHash), ct);
        if (changed == 0)
            return false;

        await notifier.PublishEntityChangedAsync(AppEntityType.Printer, observed.Id, httpContext: null, ct);
        return true;
    }

    public static FlashForgeDetail? ReadDetail(GatewayHttpResult? result) =>
        FlashForgeResponse.Read(result) is { Code: 0, Detail: { } detail } &&
        detail.Pid is null or FlashForgeDiscovery.Adventurer5MProductId ? detail : null;

    public static byte[]? FileHash(Printer printer, string? fileName) =>
        fileName is null || printer.ProtectedCheckCode is not { } key ? null :
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(fileName));

    private static string? Redact(string? value, string secret) =>
        string.IsNullOrEmpty(secret) ? null : value?.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase);

    internal sealed record Observation(Printer Printer, DateTime ObservedAt, PrinterConnectionStatus Connection,
        FlashForgeDetail? Detail = null, string? Activity = null, string? FileName = null, byte[]? FileHash = null);
}
