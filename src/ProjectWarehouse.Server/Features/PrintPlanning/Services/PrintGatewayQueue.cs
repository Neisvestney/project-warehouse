using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed record PrintGatewayQueue(
    IReadOnlyDictionary<Guid, DateTime> FreeAt,
    IReadOnlyDictionary<Guid, DateTime> PreparedAt,
    IReadOnlyDictionary<Guid, Guid> GatewayByPrinter,
    IReadOnlyDictionary<Guid, long> TransferBytes)
{
    internal static readonly PrintGatewayQueue Empty = new(new Dictionary<Guid, DateTime>(),
        new Dictionary<Guid, DateTime>(), new Dictionary<Guid, Guid>(), new Dictionary<Guid, long>());

    internal sealed record Transfer(Guid Id, Guid Gateway, long Bytes, DateTime Queued, DateTime? Retry);

    internal static async Task<PrintGatewayQueue> LoadAsync(ApplicationDbContext db, Guid warehouseId,
        DateTime now, long bytesPerMinute, CancellationToken ct)
    {
        var gateways = await db.PrintPrinters.Where(p => p.WarehouseId == warehouseId && p.GatewayId != null)
            .ToDictionaryAsync(p => p.Id, p => p.GatewayId!.Value, ct);
        if (gateways.Count == 0)
            return Empty;
        var rows = await db.PrintRuns.Where(r => r.WarehouseId == warehouseId && r.Outcome == null &&
                (r.RemoteStartPending && r.RemoteStartError == null || r.StartedAt == null && r.Printer.ReadyUntil > now) &&
                r.Printer.GatewayId != null)
            .Select(r => new
            {
                r.Id, Gateway = r.Printer.GatewayId!.Value, r.StartedAt, r.RemoteUploadRetryAt,
                Bytes = db.PrinterGCodeFiles.Any(f => f.PrinterId == r.PrinterId &&
                    f.PrinterSerialNumber == r.Printer.SerialNumber &&
                    f.Sha256 == (r.PlateVersionId != null ? r.PlateVersion!.Sha256 : r.GCodeSha256))
                    ? 0L : (r.PlateVersionId != null ? (long?)r.PlateVersion!.File.SizeBytes : r.GCodeFile!.SizeBytes) ?? 0L
            }).ToListAsync(ct);
        var pending = rows.Where(r => r.StartedAt.HasValue).Select(r =>
            new Transfer(r.Id, r.Gateway, r.Bytes, r.StartedAt!.Value, r.RemoteUploadRetryAt));
        return Forecast(pending, now, bytesPerMinute) with
        {
            GatewayByPrinter = gateways, TransferBytes = rows.ToDictionary(r => r.Id, r => r.Bytes),
        };
    }

    internal static PrintGatewayQueue Forecast(IEnumerable<Transfer> transfers, DateTime now, long rate)
    {
        var free = new Dictionary<Guid, DateTime>();
        var prepared = new Dictionary<Guid, DateTime>();
        foreach (var group in transfers.GroupBy(t => t.Gateway))
        {
            var at = now;
            var bypasses = 0;
            var pending = group.OrderBy(t => t.Retry ?? t.Queued).ThenBy(t => t.Queued).ThenBy(t => t.Id).ToList();
            while (pending.Count > 0)
            {
                var ready = pending.Where(t => t.Retry is null || t.Retry <= at).ToArray();
                if (ready.Length == 0)
                {
                    at = pending.Min(t => t.Retry!.Value);
                    continue;
                }
                var index = FlashForgeMonitor.SelectPending(ready.Select(t => t.Bytes == 0).ToArray(), bypasses);
                bypasses = index == 0 ? 0 : bypasses + 1;
                var next = ready[index];
                pending.Remove(next);
                if (next.Bytes > 0)
                    at = at.AddMinutes(PrintVisitSimulation.TransferMinutes(next.Bytes, rate));
                prepared[next.Id] = at;
            }
            free[group.Key] = at;
        }
        return Empty with { FreeAt = free, PreparedAt = prepared };
    }
}
