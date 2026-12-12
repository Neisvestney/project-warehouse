using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Services;

public sealed class WarehouseWorkScheduleService(ApplicationDbContext db) : IWarehouseWorkScheduleService
{
    public async Task<WarehouseDaySchedule?> GetDayAsync(Guid warehouseId, DateOnly date, CancellationToken ct = default)
    {
        var days = await GetDaysAsync(warehouseId, date, 1, ct);
        return days?[0];
    }

    public async Task<IReadOnlyList<WarehouseDaySchedule>?> GetDaysAsync(
        Guid warehouseId, DateOnly firstDate, int count, CancellationToken ct = default)
    {
        var warehouse = await db.Warehouses
            .Where(w => w.Id == warehouseId)
            .Select(w => new { w.TimeZoneId, w.WorkSchedule })
            .SingleOrDefaultAsync(ct);

        if (warehouse is null)
            return null;

        var zone = WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId);
        var schedule = warehouse.WorkSchedule;
        return Enumerable.Range(0, count).Select(index => new WarehouseDaySchedule(zone, schedule is not null,
            schedule?.GetIntervals(firstDate.AddDays(index))
                .Select(interval => new WarehouseWorkPeriod(ParseOffset(interval.Start), ParseOffset(interval.End)))
                .ToArray() ?? [])).ToList();
    }

    private static TimeSpan ParseOffset(string time) =>
        time == "24:00"
            ? TimeSpan.FromDays(1)
            : TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan();
}
