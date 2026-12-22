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
            .Select(w => new { w.TimeZoneId, w.PrintSettings }).SingleOrDefaultAsync(ct);
        if (warehouse is null)
            return null;

        var settings = warehouse.PrintSettings ?? WarehousePrintSettings.Default(options.Value.AllowUnattendedPrinting);
        var defaults = await ShiftDefaultsAsync(warehouseId, date, settings, ct);
        var shift = await db.PrintShifts.Where(s => s.WarehouseId == warehouseId && s.Date == date)
            .Select(s => new
            {
                s.InitialPlanJson, s.CurrentPlanJson, s.Revision, s.CapturedAt, s.PreliminaryAt,
                History = s.Revisions.OrderBy(r => r.CreatedAt).ThenBy(r => r.Number).Select(r =>
                    new PrintShiftChange(r.Number, r.Profile, r.Reason, r.CreatedAt, r.AuthorId,
                        db.Users.Where(u => u.Id == r.AuthorId).Select(u => u.FullName).FirstOrDefault(),
                        r.PreviousProfile)).ToList()
            }).SingleOrDefaultAsync(ct);
        var initial = ReadShiftPlan(shift?.InitialPlanJson, shift?.CapturedAt);
        var current = ReadShiftPlan(shift?.CurrentPlanJson, shift?.PreliminaryAt ?? shift?.History.LastOrDefault()?.CreatedAt);
        var now = Minute(DateTime.UtcNow);
        if (current is not null && current.Period.Start <= now && now < current.Period.End &&
            await LoadAsync(warehouseId, now, ct) is { } source)
        {
            var automatic = source.AutomaticStarts(source.Build(false));
            if (automatic.Count > 0)
                current = ReadShiftPlan(shift!.CurrentPlanJson, current.SavedAt, automatic, settings);
        }
        var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
        var start = current?.Period.Start ?? PrintSchedulePlanner.ToUtc(date, TimeSpan.Zero, zone);
        var end = current?.Period.End ?? (date == DateOnly.MaxValue
            ? DateTime.MaxValue : PrintSchedulePlanner.ToUtc(date.AddDays(1), TimeSpan.Zero, zone));
        var starts = await db.PrintRuns.Where(r => r.WarehouseId == warehouseId &&
            r.StartedAt >= start && r.StartedAt < end).Select(r => r.StartedAt).ToListAsync(ct);
        var releases = await output.QueryReleasesAsync(user, db.PrintAssemblyReleases
            .Where(r => r.WarehouseId == warehouseId && r.LocalDate == date), ct);
        var placed = await releases.Select(r => new
            { r.CatalogItemId, r.CatalogItemName, r.PlacedCount, r.AssembledAt, r.Quantity }).ToListAsync(ct);
        var accepted = placed.Where(r => r.PlacedCount > 0).GroupBy(r => r.CatalogItemId)
            .OrderBy(g => g.Key).Select(g => new PrintShiftQuantity(g.Key, g.First().CatalogItemName,
                g.Sum(r => (long)r.PlacedCount))).ToArray();
        var ids = new[] { initial, current }.OfType<PrintShiftPlanSummary>()
            .SelectMany(p => p.RemovedKits.Concat(p.ProjectedKits).Select(q => q.CatalogItemId)
                .Concat(p.Mix.Select(m => m.CatalogItemId))).Distinct().ToArray();
        var names = await db.CatalogItems.Where(item => ids.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.FullName, ct);
        var atRevision = new List<PrintShiftQuantity>();
        var forecast = new List<PrintShiftQuantity>();
        if (current?.LaborMinutes is not null)
        {
            var remaining = current.RemovedKits.ToDictionary(q => q.CatalogItemId, q => q.Quantity);
            foreach (var group in placed.GroupBy(r => r.CatalogItemId))
            {
                var assembled = group.Sum(r => (long)r.Quantity);
                var before = group.Where(r => r.AssembledAt <= current.SavedAt).Sum(r => (long)r.Quantity);
                atRevision.Add(new(group.Key, group.First().CatalogItemName, before));
                remaining[group.Key] = Math.Max(assembled, before + remaining.GetValueOrDefault(group.Key));
                names[group.Key] = group.First().CatalogItemName;
            }
            forecast.AddRange(remaining.Select(p => new PrintShiftQuantity(p.Key, names.GetValueOrDefault(p.Key), p.Value)));
        }
        return new(warehouseId, date, shift?.Revision ?? 0, Named(initial), Named(current),
            shift?.History ?? [], starts.Count, starts.Count(at => at <= current?.SavedAt),
            accepted, atRevision, forecast, defaults, settings.DefaultProfile,
            HasOverride(shift?.CurrentPlanJson));

        PrintShiftPlanSummary? Named(PrintShiftPlanSummary? plan) => plan is null ? null : plan with
        {
            RemovedKits = plan.RemovedKits.Select(Name).ToArray(),
            ProjectedKits = plan.ProjectedKits.Select(Name).ToArray(),
            Mix = plan.Mix.Select(m => m with { CatalogItemName = names.GetValueOrDefault(m.CatalogItemId) }).ToArray()
        };

        PrintShiftQuantity Name(PrintShiftQuantity q) => q with { CatalogItemName = names.GetValueOrDefault(q.CatalogItemId) };
    }

    private sealed record ShiftReportSnapshot(PrintSchedulePeriod Period, PrintShiftProfile Profile,
        ShiftReportAssignments? Assignments, PrintSchedulePeriod[]? Breaks, WarehousePrintMixItem[]? Mix);
    private sealed record ShiftReportAssignments(PrintVisitForecast[] Visits, PrintVisitPickup[] ManualPickups,
        PrintVisitPickup? Pickup, ShiftReportMetrics? Metrics, Dictionary<Guid, PlannedPrint>? Prints,
        Dictionary<Guid, PrintScheduleSlot?>? ManualSlots);
    private sealed record ShiftReportMetrics(Dictionary<Guid, long> RemovedKits, Dictionary<Guid, long> ProjectedKits,
        decimal LaborMinutes, Dictionary<Guid, decimal>? Carry, PrintVisitProfile? Profile, long? Shortfall);

    internal static PrintShiftPlanSummary? ReadShiftPlan(string? json, DateTime? savedAt,
        IReadOnlySet<Guid>? automatic = null, WarehousePrintSettings? settings = null)
    {
        if (json is null || savedAt is null)
            return null;
        var plan = JsonSerializer.Deserialize<ShiftReportSnapshot>(json)!;
        var assignments = plan.Assignments;
        var visits = assignments?.Visits ?? [];
        var pickups = (assignments?.ManualPickups ?? []).Concat(visits.Select(v => v.BeforeBreak)
            .Append(assignments?.Pickup).OfType<PrintVisitPickup>()).DistinctBy(p => (p.NotifyAt, p.ServiceEnd))
            .OrderBy(p => p.NotifyAt).Select(p => new PrintShiftPickup(p.NotifyAt, p.ServiceEnd, p.Printers)).ToArray();
        var slots = (assignments?.Prints?.Values.Select(p => p.Slot) ?? [])
            .Concat(assignments?.ManualSlots?.Values.OfType<PrintScheduleSlot>() ?? []);
        var metrics = assignments?.Metrics;
        var labor = metrics?.LaborMinutes;
        if (automatic is not null && settings is not null)
        {
            visits = visits.Select(visit =>
            {
                var manual = visit.Cycles.Where(c => c.Job.RunId is not { } id || !automatic.Contains(id)).ToArray();
                if (manual.Length == visit.Cycles.Count)
                    return visit;
                var walk = Math.Min(settings.WalkMinutes, (decimal)(visit.ArrivalAt - visit.NotifyAt).TotalMinutes);
                decimal Cost(int count) => Math.Min(count, settings.OperatorCount) * walk + count * settings.RemovalMinutes;
                var count = manual.Length + visit.ExtraPickups.Count;
                labor -= Cost(visit.Cycles.Count + visit.ExtraPickups.Count) - Cost(count);
                var rounds = (count + settings.OperatorCount - 1) / settings.OperatorCount;
                return visit with { Cycles = manual, ServiceEnd = visit.ArrivalAt.AddMinutes(rounds * settings.RemovalMinutes) };
            }).Where(v => v.Cycles.Count > 0 || v.ExtraPickups.Count > 0).ToArray();
        }
        return new(savedAt.Value, plan.Profile, plan.Period,
            visits.OrderBy(v => v.NotifyAt).Select(v => new PrintShiftVisit(v.NotifyAt, v.ArrivalAt, v.ServiceEnd,
                v.Cycles.Select(c => c.Job.PrinterId).Concat(v.ExtraPickups).ToArray())).ToArray(), pickups,
            Quantities(assignments?.Metrics?.RemovedKits), Quantities(assignments?.Metrics?.ProjectedKits),
            labor, plan.Breaks ?? [],
            slots.Count(s => s.ReleaseAt is null || s.ReleaseAt > plan.Period.End),
            metrics?.Shortfall, metrics?.Profile?.ReserveMinutes,
            (plan.Mix ?? []).Select(m => new PrintShiftShare(m.CatalogItemId, null, m.Percent,
                metrics?.Carry?.GetValueOrDefault(m.CatalogItemId))).ToArray());

        static PrintShiftQuantity[] Quantities(Dictionary<Guid, long>? kits) => kits?.OrderBy(pair => pair.Key)
            .Select(pair => new PrintShiftQuantity(pair.Key, null, pair.Value)).ToArray() ?? [];
    }
}
