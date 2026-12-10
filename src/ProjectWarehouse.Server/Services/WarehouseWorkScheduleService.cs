using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ProjectWarehouse.Server.Data;
using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Services;

public sealed class WarehouseWorkScheduleService(ApplicationDbContext db) : IWarehouseWorkScheduleService
{
    public async Task<WarehouseDaySchedule?> GetDayAsync(Guid warehouseId, DateOnly date, CancellationToken ct = default)
    {
        var warehouse = await db.Warehouses
            .Where(w => w.Id == warehouseId)
            .Select(w => new { w.TimeZoneId, w.WorkSchedule })
            .SingleOrDefaultAsync(ct);

        if (warehouse is null)
            return null;

        var schedule = warehouse.WorkSchedule;
        var periods = schedule?.GetIntervals(date)
            .Select(interval => new WarehouseWorkPeriod(ParseOffset(interval.Start), ParseOffset(interval.End)))
            .ToArray() ?? [];
        return new WarehouseDaySchedule(
            WarehouseWorkSchedule.ResolveTimeZone(warehouse.TimeZoneId), schedule is not null, periods);
    }

    private static TimeSpan ParseOffset(string time) =>
        time == "24:00"
            ? TimeSpan.FromDays(1)
            : TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan();
}
