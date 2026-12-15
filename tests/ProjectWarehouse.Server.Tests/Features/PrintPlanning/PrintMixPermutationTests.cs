using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintMixPermutationTests
{
    private static readonly Guid Printer = Guid.NewGuid();
    private static readonly PrintSchedulePeriod Shift = new(At(1, 9), At(1, 17));

    [Theory]
    [InlineData(true, 2, 1, 3)]
    [InlineData(false, 2, 1, 2)]
    [InlineData(true, 1, 2, 2)]
    public void OvernightPermutationAddsOnlyKitsThatFitRoundsAndProportions(bool existingRounds,
        int longQuantity, int shortQuantity, int runs)
    {
        var longItem = Guid.NewGuid();
        var shortItem = Guid.NewGuid();
        var longPart = new PrintPartQuantityDto(Guid.NewGuid(), "Long part", 1);
        var shortPart = new PrintPartQuantityDto(Guid.NewGuid(), "Short part", 1);
        var longPlate = Plate("Long plate", 360, longPart with { Quantity = longQuantity });
        var shortPlate = Plate("Short plate", 125, shortPart with { Quantity = shortQuantity });
        var plan = Plan(longItem, shortItem, longPart, shortPart, longPlate, shortPlate);
        if (existingRounds)
            plan.ReserveManual(new[] { AnchorRemoval(At(1, 11, 10)), AnchorRemoval(At(1, 13, 20)) });

        var output = plan.FillMix([new(longItem, 51), new(shortItem, 49)], new Dictionary<Guid, decimal>());

        var prints = plan.Prints.OrderBy(print => print.Slot.StartAt).ToArray();
        Assert.Equal(runs, prints.Length);
        Assert.Equal(longQuantity, output[longItem].Quantity);
        Assert.Equal((runs - 1) * shortQuantity, output[shortItem].Quantity);
        Assert.Equal(shortPlate.Id, prints[0].VersionId);
        Assert.Equal(longPlate.Id, prints[^1].VersionId);
        Assert.Equal(At(2, 9, 5), prints[^1].Slot.ReleaseAt);
    }

    [Fact]
    public void AOneMinutePlateDoesNotFillTheShiftWhenTheOtherProductHasNoSlot()
    {
        var longItem = Guid.NewGuid();
        var shortItem = Guid.NewGuid();
        var longPart = new PrintPartQuantityDto(Guid.NewGuid(), "Long part", 1);
        var shortPart = new PrintPartQuantityDto(Guid.NewGuid(), "Short part", 1);
        var longPlate = Plate("Long plate", 10_000, longPart);
        var shortPlate = Plate("Short plate", 1, shortPart);
        var plan = Plan(longItem, shortItem, longPart, shortPart, longPlate, shortPlate);

        var output = plan.FillMix([new(longItem, 90), new(shortItem, 10)], new Dictionary<Guid, decimal>());

        Assert.Equal(shortPlate.Id, Assert.Single(plan.Prints).VersionId);
        Assert.Equal(1, output[shortItem].Quantity);
        Assert.Equal(PrintMixLimit.NoSlot, output[longItem].Limit);
    }

    [Fact]
    public void PartialRunsDoNotReserveTheShiftWhenTheyCannotCompleteAKit()
    {
        var incompleteItem = Guid.NewGuid();
        var completeItem = Guid.NewGuid();
        var incompletePart = new PrintPartQuantityDto(Guid.NewGuid(), "Incomplete part", 100);
        var completePart = new PrintPartQuantityDto(Guid.NewGuid(), "Complete part", 1);
        var incompletePlate = Plate("One part per run", 1, incompletePart with { Quantity = 1 });
        var completePlate = Plate("Whole kit", 360, completePart);
        var plan = Plan(incompleteItem, completeItem, incompletePart, completePart, incompletePlate, completePlate);

        var output = plan.FillMix([new(incompleteItem, 51), new(completeItem, 49)], new Dictionary<Guid, decimal>());

        Assert.Equal(completePlate.Id, Assert.Single(plan.Prints).VersionId);
        Assert.Equal(0, output[incompleteItem].Quantity);
        Assert.Equal(PrintMixLimit.NoSlot, output[incompleteItem].Limit);
        Assert.Equal(1, output[completeItem].Quantity);
    }

    [Theory]
    [InlineData(60, false, false, 3)]
    [InlineData(480, false, false, 2)]
    [InlineData(60, true, false, 2)]
    [InlineData(60, false, true, 2)]
    public void OneSpareBatchNeedsRoomForAllMissingComponentsTomorrow(int lastComponentMinutes,
        bool unconfirmedSpare, bool allocatedSpare, int runs)
    {
        var laterPrinter = Guid.NewGuid();
        var longItem = Guid.NewGuid();
        var shortItem = Guid.NewGuid();
        var longPart = new PrintPartQuantityDto(Guid.NewGuid(), "Long part", 1);
        var firstPart = new PrintPartQuantityDto(Guid.NewGuid(), "First component", 1);
        var secondPart = new PrintPartQuantityDto(Guid.NewGuid(), "Second component", 1);
        var thirdPart = new PrintPartQuantityDto(Guid.NewGuid(), "Third component", 1);
        var longPlate = Plate("Long plate", 360, longPart with { Quantity = 2 });
        var firstPlate = Plate("First component", 125, firstPart);
        var secondPlate = Plate("Second component", 60, secondPart, laterPrinter);
        var thirdPlate = Plate("Third component", lastComponentMinutes, thirdPart, laterPrinter);
        var next = new PrintSchedulePeriod(At(2, 9), At(2, 17));
        var today = new DateOnly(2026, 12, 1);
        var planner = Planner(next);
        var warehouse = Guid.NewGuid();
        var reservedRun = new PrintRunDto(Guid.NewGuid(), warehouse, "Warehouse", laterPrinter, "Printer",
            PrinterType.Unmanaged, Guid.NewGuid(), firstPlate.Id, firstPlate.PlateName, 1, firstPlate.DurationMinutes,
            "test.gcode", [firstPart], At(1, 8), null, false, null, null, null, null, null, PrintRunStatus.Assigned, []);
        var reserved = new PrintSchedulePlacement(new(reservedRun, [laterPrinter], PrintDemandPriority.Normal, null, null),
            null, false, []);
        PrintPartSupply[] stock = [new(secondPart.PartId, 1, today, null), new(thirdPart.PartId, 1, today, null)];
        var openDemand = new PrintDemandInput(new PrintDemandDto(Guid.NewGuid(), warehouse, Guid.NewGuid(), "Product",
            1, today, PrintDemandPriority.Normal, At(1, 8), null), 0,
            [firstPart, new(Guid.NewGuid(), "Unavailable component", 1)]);
        var source = new PrintDemandService.ScheduleSource(allocatedSpare ? [openDemand] : [],
            [], new Dictionary<Guid, long>(), allocatedSpare ? [.. stock, new(firstPart.PartId, 1, today, null)] : stock,
            [longPlate, firstPlate, secondPlate, thirdPlate], new Dictionary<Guid, long>(),
            unconfirmedSpare ? [new(firstPart.PartId, 1, DateOnly.MaxValue, reservedRun.Id, IsUnconfirmed: true)] : [],
            [], today, TimeZoneInfo.Utc, new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>>
                { [longItem] = [longPart], [shortItem] = [firstPart, secondPart, thirdPart] });
        var plan = new PrintShiftPlanner(planner, Shift, source, unconfirmedSpare ? [reserved] : [], [],
            new Dictionary<Guid, DateTime>());
        var busyToday = new PrintScheduleSlot(laterPrinter, At(1, 8), At(2, 9), At(2, 9, 5),
            At(2, 9, 20), PrintSlotReason.Pinned);
        plan.ReserveManual([AnchorRemoval(At(1, 11, 10)), AnchorRemoval(At(1, 13, 20)),
            new KeyValuePair<Guid, PrintScheduleSlot?>(Guid.NewGuid(), busyToday)]);

        var output = plan.FillMix([new(longItem, 51), new(shortItem, 49)], new Dictionary<Guid, decimal>());

        Assert.Equal(runs, plan.Prints.Count);
        Assert.Equal(runs - 1, plan.Prints.Count(row => row.VersionId == firstPlate.Id));
        Assert.Equal(1, output[shortItem].Quantity);

        if (runs == 3)
        {
            var tomorrow = new PrintShiftPlanner(planner, next, source with { FreeParts = [] }, [], [],
                new Dictionary<Guid, DateTime>());
            tomorrow.ReserveEarlierPrints(plan.Prints);
            var filled = tomorrow.FillMix([new(shortItem, 100)], new Dictionary<Guid, decimal>());
            Assert.True(filled[shortItem].Quantity > 0);
            var firstKit = tomorrow.Prints.OrderBy(row => row.Slot.AvailableAt).Take(2).Select(row => row.VersionId);
            Assert.Equal(2, firstKit.Count(id => id == secondPlate.Id || id == thirdPlate.Id));
        }
    }

    private static PrintShiftPlanner Plan(Guid longItem, Guid shortItem, PrintPartQuantityDto longPart,
        PrintPartQuantityDto shortPart, PrintVersionCandidate longPlate, PrintVersionCandidate shortPlate)
    {
        var planner = Planner(new(At(2, 9), At(2, 17)));
        var source = new PrintDemandService.ScheduleSource([], [], new Dictionary<Guid, long>(), [],
            [longPlate, shortPlate], new Dictionary<Guid, long>(), [], [], new(2026, 12, 1), TimeZoneInfo.Utc,
            new Dictionary<Guid, IReadOnlyList<PrintPartQuantityDto>> { [longItem] = [longPart], [shortItem] = [shortPart] });
        return new(planner, Shift, source, [], [], new Dictionary<Guid, DateTime>());
    }

    private static PrintSchedulePlanner Planner(PrintSchedulePeriod next) =>
        new([Shift, next], TimeZoneInfo.Utc, At(1, 8), At(3, 0),
            WarehousePrintSettings.Default(true) with { PreparationMinutes = 0, OperatorCount = 2 },
            new Dictionary<Guid, int>());

    private static PrintVersionCandidate Plate(string name, int minutes, PrintPartQuantityDto output, Guid? printer = null) =>
        new(Guid.NewGuid(), name, 1, minutes, [output], [new(printer ?? Printer, "Printer", minutes + 5)]);

    private static KeyValuePair<Guid, PrintScheduleSlot?> AnchorRemoval(DateTime releaseStartsAt) =>
        new(Guid.NewGuid(), new PrintScheduleSlot(Guid.NewGuid(), At(1, 8), releaseStartsAt,
            releaseStartsAt.AddMinutes(5), releaseStartsAt.AddMinutes(20), PrintSlotReason.Pinned));

    private static DateTime At(int day, int hour, int minute = 0) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);
}
