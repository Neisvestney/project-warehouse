using System.Text.Json.Serialization;

namespace ProjectWarehouse.Server.Domain;

public sealed record WarehouseWorkSchedule(
    [property: JsonRequired] IReadOnlyList<WarehouseWorkDay> Week,
    [property: JsonRequired] IReadOnlyList<WarehouseWorkScheduleException> Exceptions)
{
    public IReadOnlyList<WarehouseWorkInterval> GetIntervals(DateOnly date)
    {
        var weekdayIndex = ((int)date.DayOfWeek + 6) % 7;
        return Exceptions.FirstOrDefault(exception => exception.Date == date)?.Intervals
            ?? Week[weekdayIndex].Intervals;
    }

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId) =>
        timeZoneId is not null && TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone)
            ? zone
            : TimeZoneInfo.Local;
}

public sealed record WarehouseWorkDay(
    [property: JsonRequired] IReadOnlyList<WarehouseWorkInterval> Intervals);

public sealed record WarehouseWorkScheduleException(
    [property: JsonRequired] DateOnly Date,
    [property: JsonRequired] IReadOnlyList<WarehouseWorkInterval> Intervals);

public sealed record WarehouseWorkInterval(
    [property: JsonRequired] string Start,
    [property: JsonRequired] string End);
