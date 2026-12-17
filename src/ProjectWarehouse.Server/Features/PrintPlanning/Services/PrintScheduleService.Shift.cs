using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    public async Task<PrintShiftSummary?> GetShiftAsync(Guid warehouseId, DateOnly date, ClaimsPrincipal user,
        CancellationToken ct)
    {
        var warehouse = await db.Warehouses.Where(w => w.Id == warehouseId)
            .Select(w => new { w.TimeZoneId }).SingleOrDefaultAsync(ct);
        if (warehouse is null)
            return null;

        var shift = await db.PrintShifts.Where(s => s.WarehouseId == warehouseId && s.Date == date)
            .Select(s => new
            {
                s.InitialPlanJson, s.CurrentPlanJson, s.Revision, s.CapturedAt, s.PreliminaryAt,
                History = s.Revisions.OrderBy(r => r.Number).Select(r =>
                    new PrintShiftChange(r.Number, r.Profile, r.Reason, r.CreatedAt, r.AuthorId)).ToList()
            }).SingleOrDefaultAsync(ct);
        var initial = ReadShiftPlan(shift?.InitialPlanJson, shift?.CapturedAt);
        var current = ReadShiftPlan(shift?.CurrentPlanJson, shift?.PreliminaryAt ?? shift?.History.LastOrDefault()?.CreatedAt);
        var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
        var start = current?.Period.Start ?? PrintSchedulePlanner.ToUtc(date, TimeSpan.Zero, zone);
        var end = current?.Period.End ?? (date == DateOnly.MaxValue
            ? DateTime.MaxValue : PrintSchedulePlanner.ToUtc(date.AddDays(1), TimeSpan.Zero, zone));
        var starts = await db.PrintRuns.CountAsync(r => r.WarehouseId == warehouseId &&
            r.StartedAt >= start && r.StartedAt < end, ct);
        var releases = await output.QueryReleasesAsync(user, db.PrintAssemblyReleases
            .Where(r => r.WarehouseId == warehouseId && r.LocalDate == date), ct);
        var placed = await releases.Select(r => new { r.CatalogItemId, r.CatalogItemName, r.PlacedCount }).ToListAsync(ct);
        var accepted = placed.Where(r => r.PlacedCount > 0).GroupBy(r => r.CatalogItemId)
            .OrderBy(g => g.Key).Select(g => new PrintShiftQuantity(g.Key, g.First().CatalogItemName,
                g.Sum(r => (long)r.PlacedCount))).ToArray();
        var ids = new[] { initial, current }.OfType<PrintShiftPlanSummary>()
            .SelectMany(p => p.RemovedKits.Concat(p.ProjectedKits)).Select(q => q.CatalogItemId).Distinct().ToArray();
        var names = await db.CatalogItems.Where(item => ids.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.FullName, ct);
        return new(warehouseId, date, shift?.Revision ?? 0, Named(initial), Named(current),
            shift?.History ?? [], starts, accepted);

        PrintShiftPlanSummary? Named(PrintShiftPlanSummary? plan) => plan is null ? null : plan with
        {
            RemovedKits = plan.RemovedKits.Select(Name).ToArray(),
            ProjectedKits = plan.ProjectedKits.Select(Name).ToArray()
        };

        PrintShiftQuantity Name(PrintShiftQuantity q) => q with { CatalogItemName = names.GetValueOrDefault(q.CatalogItemId) };
    }

    private sealed record ShiftReportSnapshot(PrintSchedulePeriod Period, PrintShiftProfile Profile,
        ShiftReportAssignments? Assignments);
    private sealed record ShiftReportAssignments(PrintVisitForecast[] Visits, PrintVisitPickup[] ManualPickups,
        PrintVisitPickup? Pickup, ShiftReportMetrics? Metrics);
    private sealed record ShiftReportMetrics(Dictionary<Guid, long> RemovedKits, Dictionary<Guid, long> ProjectedKits,
        decimal LaborMinutes);

    internal static PrintShiftPlanSummary? ReadShiftPlan(string? json, DateTime? savedAt)
    {
        if (json is null || savedAt is null)
            return null;
        var plan = JsonSerializer.Deserialize<ShiftReportSnapshot>(json)!;
        var assignments = plan.Assignments;
        var visits = assignments?.Visits ?? [];
        var pickups = (assignments?.ManualPickups ?? []).Concat(visits.Select(v => v.BeforeBreak)
            .Append(assignments?.Pickup).OfType<PrintVisitPickup>()).DistinctBy(p => (p.NotifyAt, p.ServiceEnd))
            .OrderBy(p => p.NotifyAt).Select(p => new PrintShiftPickup(p.NotifyAt, p.ServiceEnd, p.Printers)).ToArray();
        return new(savedAt.Value, plan.Profile, plan.Period,
            visits.OrderBy(v => v.NotifyAt).Select(v => new PrintShiftVisit(v.NotifyAt, v.ArrivalAt, v.ServiceEnd,
                v.Cycles.Select(c => c.Job.PrinterId).ToArray())).ToArray(), pickups,
            Quantities(assignments?.Metrics?.RemovedKits), Quantities(assignments?.Metrics?.ProjectedKits),
            assignments?.Metrics?.LaborMinutes);

        static PrintShiftQuantity[] Quantities(Dictionary<Guid, long>? kits) => kits?.OrderBy(pair => pair.Key)
            .Select(pair => new PrintShiftQuantity(pair.Key, null, pair.Value)).ToArray() ?? [];
    }
}
