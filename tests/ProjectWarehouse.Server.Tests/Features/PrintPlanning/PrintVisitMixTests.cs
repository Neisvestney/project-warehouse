using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintVisitMixTests
{
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();
    private readonly PrintPartQuantityDto left = new(Guid.NewGuid(), "Left", 1);
    private readonly PrintPartQuantityDto right = new(Guid.NewGuid(), "Right", 1);

    [Fact]
    public void UsesUnpairedStockBeforePrintingBothSides()
    {
        var single = Plate(left);
        var pair = Plate(left, right);
        var stock = new Dictionary<Guid, long> { [right.PartId] = 4, [left.PartId] = 1 };
        var jobs = PrintVisitMix.Build([pair, single],
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [first] = [left, right] },
            stock, [new(first, 100)], new Dictionary<Guid, decimal>(), 4);

        Assert.Equal(new[] { single.Id, single.Id, single.Id, pair.Id }, jobs.Select(job => job.Id));
        Assert.All(jobs, job => Assert.Equal(first, job.MixCatalogItemId));
        Assert.Equal(4, stock[right.PartId]);
    }

    [Fact]
    public void BalancesCompletedKitsIncludingBatchOutputAndCarry()
    {
        var batch = Plate(left with { Quantity = 2 });
        var single = Plate(right);
        var jobs = PrintVisitMix.Build([single, batch],
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [first] = [left], [second] = [right] },
            new Dictionary<Guid, long>(), [new(first, 50), new(second, 50)],
            new Dictionary<Guid, decimal> { [first] = 0.1m, [second] = -0.1m }, 4);

        Assert.Equal(new[] { batch.Id, single.Id, single.Id, batch.Id }, jobs.Select(job => job.Id));
        Assert.Equal(new Guid?[] { first, second, second, first }, jobs.Select(job => job.MixCatalogItemId));
    }

    [Fact]
    public void StopsAfterUsefulPartialKitWhenOtherProductHasZeroShare()
    {
        var single = Plate(left);
        var jobs = PrintVisitMix.Build([single],
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [first] = [left, right], [second] = [left] },
            new Dictionary<Guid, long>(), [new(first, 100), new(second, 0)],
            new Dictionary<Guid, decimal> { [second] = 10 }, 10);

        Assert.Single(jobs);
    }

    private static PrintVersionCandidate Plate(params PrintPartQuantityDto[] output) =>
        new(Guid.NewGuid(), "Plate", 1, 10, output, [new(Guid.NewGuid(), "Printer", 12)]);
}
