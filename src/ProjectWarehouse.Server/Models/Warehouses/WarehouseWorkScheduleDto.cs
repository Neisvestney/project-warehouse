using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Models.Warehouses;

public sealed record WarehouseWorkScheduleDto(
    Guid Id, string Name, string TimeZoneId, WarehouseWorkSchedule? WorkSchedule);
