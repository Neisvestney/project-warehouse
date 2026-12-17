using System.Text.Json;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintShiftSummaryTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
    private static readonly PrintSchedulePeriod Period = new(Start, Start.AddHours(8));

    [Fact]
    public void MissingInitialAndSnapshotWithoutVisitsRemainDistinct()
    {
        Assert.Null(PrintScheduleService.ReadShiftPlan(null, null));
        var json = JsonSerializer.Serialize(new { Period, Profile = PrintShiftProfile.Normal });
        var plan = PrintScheduleService.ReadShiftPlan(json, Start)!;
        Assert.Empty(plan.Visits);
        Assert.Null(plan.LaborMinutes);
        Assert.Equal(Period, plan.Period);
    }

    [Fact]
    public void ReportKeepsSavedTimeAndCountsEachPickupOnce()
    {
        var id = Guid.NewGuid();
        var item = Guid.NewGuid();
        var job = new PrintVisitJob(id, "a", 100, 1, 60);
        var pickup = new PrintVisitPickup(Start, Start.AddMinutes(10), [id]);
        var visit = new PrintVisitForecast(Start, Start.AddHours(1), Start.AddMinutes(65), Start.AddMinutes(70),
            [new(job, default, default, Start.AddMinutes(70), Start.AddMinutes(71), Start.AddMinutes(131))])
        {
            BeforeBreak = pickup
        };
        var json = JsonSerializer.Serialize(new
        {
            Period, Profile = PrintShiftProfile.Busy,
            Assignments = new
            {
                Visits = new[] { visit }, ManualPickups = new[] { pickup },
                Pickup = new PrintVisitPickup(Start.AddHours(3), Start.AddMinutes(190), [id]),
                Metrics = new
                {
                    RemovedKits = new Dictionary<Guid, long> { [item] = 2 },
                    ProjectedKits = new Dictionary<Guid, long> { [item] = 4 }, LaborMinutes = 12.5m
                }
            }
        });
        var plan = PrintScheduleService.ReadShiftPlan(json, Start.AddHours(-1))!;
        Assert.Equal(Start.AddHours(-1), plan.SavedAt);
        Assert.Equal(PrintShiftProfile.Busy, plan.Profile);
        Assert.Equal(id, Assert.Single(Assert.Single(plan.Visits).PrinterIds));
        Assert.Equal(2, plan.Pickups.Count);
        Assert.Equal(2, Assert.Single(plan.RemovedKits).Quantity);
        Assert.Equal(4, Assert.Single(plan.ProjectedKits).Quantity);
        Assert.Equal(12.5m, plan.LaborMinutes);
    }
}
