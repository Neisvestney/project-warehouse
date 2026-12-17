using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitWindowTests
{
    [Fact]
    public void OverdueQueueBlocksPrinterButReleasedPartsRetainWarehouseAvailability()
    {
        var start = new DateTime(2026, 12, 17, 22, 0, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid();
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(3), "Test", "Test");
        var window = PrintScheduleService.VisitWindow(new(start, start.AddHours(8)), start,
            WarehousePrintSettings.Default(true), [new(id, "A", default, true)], [], new Dictionary<Guid, DateTime>(),
            gcodeTransferBytesPerMinute: 12_000_000);
        var input = new PrintVisitInput(window, new Dictionary<Guid, int>(), new Dictionary<Guid, PrintVisitFile>(),
            [], new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>(), new Dictionary<Guid, long>(), [],
            new Dictionary<Guid, decimal>(), new(15, 55, 4))
        {
            DemandSource = new([], [], new Dictionary<Guid, long>(), [], [], new Dictionary<Guid, long>(), [], [],
                new(2026, 12, 18), zone, new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>())
        };
        var run = new PrintRunDto(Guid.NewGuid(), Guid.NewGuid(), "Warehouse", id, "A", PrinterType.Unmanaged,
            Guid.NewGuid(), Guid.NewGuid(), "Plate", 1, 60, "test.gcode", [new(Guid.NewGuid(), "Part", 2)],
            start.AddHours(-2), start.AddHours(-1), false, null, null, null, null, null, PrintRunStatus.Assigned, []);
        var queued = new PrintSchedulePlacement(new(run, [id], PrintDemandPriority.Normal, null, null),
            new(id, start, start.AddHours(1), start.AddHours(2), start.AddHours(3), default), false, []);
        var released = run with
        {
            Id = Guid.NewGuid(), StartedAt = start.AddHours(-2), EndedAt = start.AddHours(-1),
            BedReleasedAt = start.AddMinutes(-30), Outcome = PrintRunOutcome.Completed
        };
        var at = start.AddMinutes(15);
        var previous = queued with
        {
            Input = queued.Input with { Run = released },
            Slot = new(id, released.StartedAt.Value, released.EndedAt.Value, released.BedReleasedAt, at, default)
        };
        var snapshot = PrintVisitSnapshot.TryCreate(input, start, [queued, previous])!;
        Assert.Contains(id, snapshot.BlockedPrinterIds);
        Assert.Empty(snapshot.Input.Window.ReadyAt);
        Assert.Empty(snapshot.Input.OnBeds);
        var lot = Assert.Single(snapshot.Input.ExpectedParts);
        Assert.Equal(released.Id, lot.RunId);
        Assert.Equal(at, lot.AvailableAt);
        Assert.Equal(new DateOnly(2026, 12, 18), lot.AvailableOn);
    }

    [Fact]
    public void ConfirmedKitsReduceShareWithoutChangingTotalCarry()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var carry = new Dictionary<Guid, decimal> { [a] = 1, [b] = -1 };
        PrintScheduleService.ApplyConfirmedOutput([new(a, 60), new(b, 40)],
            new Dictionary<Guid, int> { [a] = 5 }, carry);
        Assert.Equal(-1m, carry[a]);
        Assert.Equal(1m, carry[b]);
    }

    [Fact]
    public void RepeatedLaunchWaitsAfterRemovalEvenWithCachedFile()
    {
        var start = new DateTime(2026, 12, 17, 6, 30, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid();
        var settings = WarehousePrintSettings.Default(true) with { BetweenRunsMinutes = 10 };
        var window = PrintScheduleService.VisitWindow(new(start, start.AddHours(8)), start, settings,
            [new(id, "A", default, true)], [], new Dictionary<Guid, DateTime>(), gcodeTransferBytesPerMinute: 12_000_000);
        var simulation = new PrintVisitSimulation(window);
        var job = new PrintVisitJob(id, "ab", 1, 10, 40);
        var first = simulation.TryAppend([job])!;
        Assert.Equal(first.ServiceEnd.AddMinutes(1), first.Cycles.Single().PreparationAt);
        var next = new PrintVisitSimulation(simulation.RemainingWindow()).TryAppend([job])!;
        Assert.Equal(next.ServiceEnd.AddMinutes(10), next.Cycles.Single().PreparationAt);
    }

    [Fact]
    public void ExcludesExternalAndUnavailablePrintersAndHonorsRemainingPause()
    {
        var start = new DateTime(2026, 12, 17, 6, 30, 0, DateTimeKind.Utc);
        var now = start.AddMinutes(25);
        var printers = Enumerable.Range(1, 4)
            .Select(i => new PrintSchedulePrinter(Guid.NewGuid(), i.ToString(), default, i != 4)).ToArray();
        var releases = new Dictionary<Guid, DateTime>
        {
            [printers[0].Id] = now.AddMinutes(-3),
            [printers[1].Id] = start
        };
        var settings = WarehousePrintSettings.Default(true) with { BetweenRunsMinutes = 10 };
        var window = PrintScheduleService.VisitWindow(new(start, start.AddHours(8)), now, settings, printers,
            [new(printers[2].Id, start, null, 90, null, false, false)], releases, gcodeTransferBytesPerMinute: 12_000_000);

        Assert.Equal(2, window.ReadyAt.Count);
        Assert.Equal(now.AddMinutes(7), window.ReadyAt[printers[0].Id]);
        Assert.Equal(start.AddMinutes(10), window.ReadyAt[printers[1].Id]);
        Assert.Equal(now, window.OperatorFreeAt);
        var simulation = new PrintVisitSimulation(window);
        var job = new PrintVisitJob(printers[1].Id, "ab", 1, 10, 40);
        Assert.Null(simulation.TryAppend([job], start.AddMinutes(9)));
        Assert.Equal(now, simulation.TryAppend([job], start.AddMinutes(10))!.ArrivalAt);
    }
}
