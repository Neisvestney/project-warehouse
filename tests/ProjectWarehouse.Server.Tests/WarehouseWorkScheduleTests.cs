using ProjectWarehouse.Server.Domain;

namespace ProjectWarehouse.Server.Tests;

public class WarehouseWorkScheduleTests
{
    [Theory]
    [InlineData(14, "09:00")]
    [InlineData(15, null)]
    [InlineData(20, "11:00")]
    [InlineData(21, null)]
    [InlineData(27, "13:00")]
    public void GetIntervals_UsesDateExceptionOrWeekday(int day, string? expectedStart)
    {
        var closed = new WarehouseWorkDay([]);
        var schedule = new WarehouseWorkSchedule(
            [new WarehouseWorkDay([new("09:00", "18:00")]), closed, closed, closed, closed, closed,
                new WarehouseWorkDay([new("11:00", "15:00")])],
            [new(new DateOnly(2026, 12, 21), []), new(new DateOnly(2026, 12, 27), [new("13:00", "24:00")])]);

        var intervals = schedule.GetIntervals(new DateOnly(2026, 12, day));

        if (expectedStart is null)
            Assert.Empty(intervals);
        else
            Assert.Equal(expectedStart, Assert.Single(intervals).Start);
    }
}
