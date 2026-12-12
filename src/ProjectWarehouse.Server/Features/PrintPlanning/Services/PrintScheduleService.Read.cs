using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Access;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

internal sealed partial class PrintScheduleService
{
    private async Task<ScheduleSource?> LoadAsync(Guid warehouseId, DateTime asOf, CancellationToken ct,
        IReadOnlyCollection<Guid>? lockedPrinters = null)
    {
        var warehouse = await db.Warehouses.Where(row => row.Id == warehouseId)
            .Select(row => new { row.TimeZoneId }).SingleOrDefaultAsync(ct);
        if (warehouse is null)
            return null;

        var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
        var today = PrintSchedulePlanner.LocalDate(asOf, zone);
        var startsAt = PrintSchedulePlanner.ToUtc(today, TimeSpan.Zero, zone);
        var endsAt = PrintSchedulePlanner.ToUtc(today.AddDays(HorizonDays), TimeSpan.Zero, zone);
        var (configured, periods) = await LoadPeriodsAsync(warehouseId, today, ct);

        var printers = await db.PrintPrinters.Where(printer => printer.WarehouseId == warehouseId)
            .OrderBy(printer => printer.Name).ThenBy(printer => printer.Id)
            .Select(printer => new PrintSchedulePrinter(printer.Id, printer.Name, printer.Type, printer.IsActive))
            .ToListAsync(ct);
        var localPrinterIds = printers.Select(printer => printer.Id).ToList();
        var runs = db.PrintRuns.Where(run => run.WarehouseId == warehouseId &&
            ((run.StartedAt == null && run.Outcome == null) ||
             (run.StartedAt != null && (run.BedReleasedAt == null || run.InspectedAt == null ||
                 run.BedReleasedAt >= startsAt))));
        var snapshots = await runs.AsSplitQuery().OrderBy(run => run.Id).Select(PrintRunDto.Projection).ToListAsync(ct);
        var updates = await runs.Where(run => run.ScheduleUpdatedAt != null)
            .ToDictionaryAsync(run => run.Id, run => run.ScheduleUpdatedAt, ct);
        var versionIds = snapshots.Select(run => run.PlateVersionId).Distinct().ToList();
        var versions = await db.PrintPlateVersions.Where(version => versionIds.Contains(version.Id)).AsSplitQuery()
            .Select(version => new
            {
                version.Id, version.AnyPrinter,
                Compatible = version.CompatiblePrinters.Select(link => link.PrinterId).ToList(),
            }).ToDictionaryAsync(version => version.Id, ct);
        var external = await db.PrintRuns.Where(run => run.WarehouseId != warehouseId &&
                localPrinterIds.Contains(run.PrinterId) && run.StartedAt != null && run.BedReleasedAt == null)
            .OrderBy(run => run.PrinterId)
            .Select(run => new PrintScheduleOccupancy(run.PrinterId, run.StartedAt!.Value, run.EndedAt,
                run.PlateVersion.DurationMinutes!.Value)).ToListAsync(ct);
        var demand = await demandService.LoadScheduleSourceAsync(warehouseId, lockedPrinters, asOf, ct);
        var estimated = demand.Calculate();
        var demandById = estimated.Demands.ToDictionary(row => row.Demand.Id, row => row.Demand);
        var priority = estimated.RunAllocations.GroupBy(allocation => allocation.RunId)
            .ToDictionary(group => group.Key, group => group.Select(link => demandById[link.DemandId])
                .OrderByDescending(row => row.Priority).ThenBy(row => row.DueDate).First());
        var inputs = snapshots.Select(run =>
        {
            var version = versions[run.PlateVersionId];
            var compatible = printers.Where(printer => printer.IsActive &&
                    (version.AnyPrinter || version.Compatible.Contains(printer.Id)))
                .Select(printer => printer.Id).Order().ToList();
            var demandForRun = priority.GetValueOrDefault(run.Id);
            return new PrintScheduleRunInput(run, compatible, demandForRun?.Priority ?? PrintDemandPriority.Normal,
                demandForRun?.DueDate, updates.GetValueOrDefault(run.Id));
        }).ToList();

        return new ScheduleSource(warehouseId, zone, startsAt, endsAt, asOf, configured, periods, printers, inputs,
            external, demand, options.Value.AllowUnattendedPrinting);
    }

    private async Task<(bool Configured, IReadOnlyList<PrintSchedulePeriod> Periods)> LoadPeriodsAsync(
        Guid warehouseId, DateOnly today, CancellationToken ct)
    {
        var days = await warehouseSchedule.GetDaysAsync(warehouseId, today, HorizonDays, ct);
        if (days is null || !days[0].IsConfigured)
            return (false, []);
        var periods = new List<PrintSchedulePeriod>();
        for (var index = 0; index < days.Count; index++)
        {
            var date = today.AddDays(index);
            var day = days[index];
            foreach (var period in day.Periods)
            {
                var start = PrintSchedulePlanner.ToUtc(date, period.Start, day.TimeZone);
                var end = PrintSchedulePlanner.ToUtc(date, period.End, day.TimeZone, isEnd: true);
                if (end <= start)
                    continue;
                if (periods.LastOrDefault() is { } previous && previous.End >= start)
                    periods[^1] = previous with { End = previous.End > end ? previous.End : end };
                else
                    periods.Add(new(start, end));
            }
        }
        return (true, periods);
    }

    private async Task<PrintScheduleBoard> BoardAsync(
        ScheduleSource source, SchedulePlan plan, ClaimsPrincipal user, CancellationToken ct)
    {
        var rows = source.LocalPrinters.Concat(source.Inputs.Select(input => input.Run)
                .Where(run => source.LocalPrinters.All(printer => printer.Id != run.PrinterId))
                .DistinctBy(run => run.PrinterId)
                .Select(run => new PrintSchedulePrinter(run.PrinterId, run.PrinterName, run.PrinterType, false)))
            .ToList();
        var tasks = await TasksAsync(source, plan, user, ct);
        var zoneId = source.Zone.IanaId();
        var today = PrintSchedulePlanner.LocalDate(source.AsOf, source.Zone);
        var days = Enumerable.Range(0, HorizonDays + 1)
            .Select(index => PrintSchedulePlanner.ToUtc(today.AddDays(index), TimeSpan.Zero, source.Zone)).ToList();
        return new(zoneId, source.StartsAt, source.EndsAt, source.AsOf, source.Configured,
            source.Unattended, days, source.Periods, rows, plan.Runs, plan.Demands, tasks);
    }

    private sealed record ScheduleSource(
        Guid WarehouseId, TimeZoneInfo Zone, DateTime StartsAt, DateTime EndsAt, DateTime AsOf, bool Configured,
        IReadOnlyList<PrintSchedulePeriod> Periods, IReadOnlyList<PrintSchedulePrinter> LocalPrinters,
        IReadOnlyList<PrintScheduleRunInput> Inputs, IReadOnlyList<PrintScheduleOccupancy> External,
        PrintDemandService.ScheduleSource Demand, bool Unattended)
    {
        internal SchedulePlan Build(bool propose, MovePrintScheduleRunRequest? move = null)
        {
            var placements = new PrintSchedulePlanner(Periods, Zone, AsOf, EndsAt, Unattended)
                .Build(Inputs, External, propose, move);
            var readyByRun = placements.Where(row => row.Slot?.AvailableAt is not null)
                .ToDictionary(row => row.Input.Run.Id, row => row.Slot!.AvailableAt!.Value);
            var coverage = Demand.Calculate(readyByRun);
            var demands = coverage.Demands.Select(row => new PrintScheduleDemand(row.Demand, row.RemainingQuantity,
                row.LateAssignedQuantity, coverage.AssignedAvailability.TryGetValue(row.Demand.Id, out var ready)
                    ? ready : null)).ToList();
            var demandById = demands.ToDictionary(row => row.Demand.Id);
            var runAllocations = coverage.RunAllocations.ToLookup(allocation => allocation.RunId);
            var display = placements.Select(row =>
            {
                var run = row.Input.Run;
                var partNames = run.ExpectedOutputs.ToDictionary(part => part.PartId, part => part.PartName);
                var allocations = runAllocations[run.Id].Select(link =>
                {
                    var demand = demandById[link.DemandId].Demand;
                    return new PrintScheduleAllocation(demand.Id, demand.CatalogItemName, demand.Priority, demand.DueDate,
                        link.PartId, partNames[link.PartId], link.Quantity,
                        PrintSchedulePlanner.LocalDate(readyByRun[run.Id], Zone) > demand.DueDate);
                }).ToList();
                return new PrintScheduleRun(run, row.Slot, row.IsPinned, row.Input.CompatiblePrinterIds, row.Issues,
                    allocations);
            }).ToList();
            return new SchedulePlan(placements, demands, display, readyByRun);
        }
    }

    private sealed record SchedulePlan(
        IReadOnlyList<PrintSchedulePlacement> Placements, IReadOnlyList<PrintScheduleDemand> Demands,
        IReadOnlyList<PrintScheduleRun> Runs, IReadOnlyDictionary<Guid, DateTime> Availability);
}
