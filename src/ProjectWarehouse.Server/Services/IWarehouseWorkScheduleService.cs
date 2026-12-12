namespace ProjectWarehouse.Server.Services;

public interface IWarehouseWorkScheduleService
{
    /// <summary>Reads the schedule for a warehouse-local date. Returns null when the warehouse does not exist.</summary>
    Task<WarehouseDaySchedule?> GetDayAsync(Guid warehouseId, DateOnly date, CancellationToken ct = default);
    Task<IReadOnlyList<WarehouseDaySchedule>?> GetDaysAsync(Guid warehouseId, DateOnly firstDate, int count,
        CancellationToken ct = default);
}

public sealed record WarehouseDaySchedule(
    TimeZoneInfo TimeZone,
    bool IsConfigured,
    IReadOnlyList<WarehouseWorkPeriod> Periods);

/// <summary>Local clock offsets within the date. An end of 24 hours denotes the next local midnight.</summary>
public sealed record WarehouseWorkPeriod(TimeSpan Start, TimeSpan End);
