using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitSimulationTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly PrintVisitJob Job = new(A, "ab", 8_000_001, 10, 128);

    [Fact]
    public void SeparateGatewaysTransferInParallelAndKeepTheirOwnBacklog()
    {
        var window = new PrintVisitWindow(new(Start, Start.AddMinutes(420)), 5, 4, 8_000_000, Start, Start,
            new Dictionary<Guid, DateTime> { [A] = Start, [B] = Start }, [])
        {
            GatewayByPrinter = new Dictionary<Guid, Guid> { [A] = A, [B] = B },
            GatewayTimes = new Dictionary<Guid, DateTime> { [A] = Start.AddMinutes(30) }
        };
        var simulation = new PrintVisitSimulation(window);
        var visit = simulation.TryAppend([Job, Job with { PrinterId = B }])!;
        Assert.Equal(Start.AddMinutes(32), visit.Cycles[0].PreparationAt);
        Assert.Equal(Start.AddMinutes(15), visit.Cycles[1].PreparationAt);
        Assert.Equal(Start.AddMinutes(32), simulation.RemainingWindow().GatewayTimes[A]);
        Assert.Equal(Start.AddMinutes(15), simulation.RemainingWindow().GatewayTimes[B]);
    }

    [Fact]
    public void AttendedJobsClearTheBedBeforeLunchAndRestartAfterwards()
    {
        var window = new PrintVisitWindow(new(Start, Start.AddMinutes(420)), 5, 4, 8_000_000, Start, Start,
            new Dictionary<Guid, DateTime> { [A] = Start }, [])
        {
            AllowUnattendedPrinting = false, Breaks = [new(Start.AddMinutes(180), Start.AddMinutes(240))]
        };
        var simulation = new PrintVisitSimulation(window);
        var first = simulation.TryAppend([Job])!;
        var next = simulation.TryAppend([Job])!;
        Assert.Equal(first.Cycles[0].FinishedAt.AddMinutes(9), next.BeforeBreak!.ServiceEnd);
        Assert.Equal(Start.AddMinutes(240), next.NotifyAt);
        Assert.Equal(Start.AddMinutes(250), window.HandledAt(Start.AddMinutes(175)));
        var nearLunch = window with { OperatorFreeAt = Start.AddMinutes(175), AllowUnattendedPrinting = true };
        Assert.Equal(Start.AddMinutes(240), new PrintVisitSimulation(nearLunch).TryAppend([Job])!.NotifyAt);
        Assert.Null(new PrintVisitSimulation(nearLunch).TryAppend([Job], nearLunch.OperatorFreeAt));
        var unattended = window with { OperatorFreeAt = Start.AddMinutes(150), AllowUnattendedPrinting = true };
        Assert.Equal(Start.AddMinutes(150), new PrintVisitSimulation(unattended).TryAppend([Job])!.NotifyAt);
    }

    [Fact]
    public void TeamSharesOneWalkAndFinishesBeforeTheGatewayStarts()
    {
        var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        var jobs = ids.Select(id => Job with { PrinterId = id }).ToArray();
        var settings = WarehousePrintSettings.Default(true) with
        {
            OperatorCount = 2, RemovalMinutes = 4
        };
        var window = PrintScheduleService.VisitWindow(new(Start, Start.AddMinutes(35)), Start, settings,
            ids.Select(id => new PrintSchedulePrinter(id, "Printer", default, true)).ToArray(), [],
            new Dictionary<Guid, DateTime>(), gcodeTransferBytesPerMinute: 8_000_000);
        var visit = new PrintVisitSimulation(window).TryAppend(jobs)!;
        Assert.Equal(Start.AddMinutes(21), visit.ServiceEnd);
        Assert.Equal(Start.AddMinutes(35), visit.Cycles[^1].PreparationAt);
        Assert.Equal(38m, window.LaborMinutes(7, 5));
        Assert.Equal(9m, window.LaborMinutes(1, 5));
        Assert.Null(new PrintVisitSimulation(window with { OperatorCount = 1 }).TryAppend(jobs));
        Assert.Null(new PrintVisitSimulation(window with { Reservations = [new(Start.AddMinutes(34), Start.AddMinutes(35))] })
            .TryAppend(jobs, Start));
    }

    [Fact]
    public void WaitsForLastBedThenWalksAndServicesWholeGroupBeforeSerialCommands()
    {
        var ready = new Dictionary<Guid, DateTime> { [A] = Start, [B] = Start.AddMinutes(12) };
        var visits = PrintVisitSimulation.TryBuild(new(Start, Start.AddMinutes(500)), 5, 4, 8_000_000,
            Start.AddMinutes(8), Start.AddMinutes(27), ready, [(B, "AB")],
            [[Job, Job with { PrinterId = B }], [Job]])!;

        var first = visits[0];
        Assert.Equal(Start.AddMinutes(12), first.NotifyAt);
        Assert.Equal(Start.AddMinutes(17), first.ArrivalAt);
        Assert.Equal(Start.AddMinutes(25), first.ServiceEnd);
        Assert.Equal(TimeSpan.FromMinutes(2), first.Cycles[0].GatewayWait);
        Assert.Equal(TimeSpan.FromMinutes(2), first.Cycles[0].Transfer);
        Assert.Equal(TimeSpan.FromMinutes(4), first.Cycles[1].GatewayWait);
        Assert.Equal(TimeSpan.Zero, first.Cycles[1].Transfer);
        Assert.Equal(Start.AddMinutes(39), first.Cycles[0].PrintingAt);
        Assert.Equal(Start.AddMinutes(167), visits[1].NotifyAt);
        Assert.Equal(TimeSpan.Zero, visits[1].Cycles.Single().Transfer);
        Assert.Equal(Start, ready[A]);
    }

    [Theory]
    [InlineData(0, 11, true)]
    [InlineData(1, 11, false)]
    [InlineData(0, 8, false)]
    public void DelayCanPushServiceOrTransferPastClosing(int late, int length, bool fits)
    {
        var result = PrintVisitSimulation.TryBuild(new(Start, Start.AddMinutes(length)), 5, 4, 8_000_000,
            Start.AddMinutes(late), Start, new Dictionary<Guid, DateTime> { [A] = Start }, [], [[Job]]);
        Assert.Equal(fits, result is not null);
    }

    [Theory]
    [InlineData(3, 433)]
    [InlineData(6, 463)]
    [InlineData(9, 503)]
    public void ReplaysThreeWavesOnEighteenPrintersWithOvernightFinalWave(int size, int lastUpload)
    {
        var printers = Enumerable.Range(0, 18).Select(_ => Guid.NewGuid()).ToArray();
        var groups = new List<IReadOnlyList<PrintVisitJob>>();
        foreach (var (hash, bytes, minutes) in new[] { ("B", 16_530_471, 128), ("B", 16_530_471, 128), ("U", 30_179_604, 356) })
            foreach (var batch in printers.Chunk(size))
                groups.Add(batch.Select(id => new PrintVisitJob(id, hash, bytes, 10, minutes)).ToArray());

        var ready = printers.ToDictionary(id => id, _ => Start);
        IReadOnlyList<PrintVisitForecast>? Simulate(int length) => PrintVisitSimulation.TryBuild(
            new(Start, Start.AddMinutes(length)), 5, 4, 8_000_000, Start, Start, ready, [], groups);

        Assert.Equal(lastUpload <= 500, Simulate(500) is not null);
        var plan = Simulate(lastUpload)!;
        Assert.Equal(54 / size, plan.Count);
        Assert.Equal(36, plan.SelectMany(v => v.Cycles).Count(c => c.Transfer > TimeSpan.Zero));
        Assert.Equal(Start.AddMinutes(lastUpload), plan.Last().Cycles.Last().PreparationAt);
        Assert.All(plan.TakeLast(18 / size).SelectMany(v => v.Cycles),
            cycle => Assert.True(cycle.FinishedAt > Start.AddMinutes(500)));
    }
}
