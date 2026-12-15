using ProjectWarehouse.Server.Features.PrintPlanning.Models;
using ProjectWarehouse.Server.Features.PrintPlanning.Services;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class PrintMixCarryTests
{
    [Theory]
    [InlineData(0, 2, 0, 0)]
    [InlineData(1, 2, 0, 1)]
    [InlineData(2, 2, 0, 1)]
    [InlineData(1, 0, 0, 0)]
    [InlineData(1, 0, 1, 1)]
    public void ConfirmedPartsFinishCarriedKitOnlyWhenAllComponentsArePresent(int thirdPartToday,
        int carriedInStock, int alreadyAssembled, int expected)
    {
        var firstPart = new PrintPartQuantityDto(Guid.NewGuid(), "First part", 1);
        var secondPart = new PrintPartQuantityDto(Guid.NewGuid(), "Second part", 2);
        var thirdPart = new PrintPartQuantityDto(Guid.NewGuid(), "Third part", 1);
        var earlier = new Dictionary<Guid, long>
        {
            [firstPart.PartId] = 4,
            [secondPart.PartId] = 4,
            [thirdPart.PartId] = 2,
        };
        var current = new Dictionary<Guid, long>
        {
            [secondPart.PartId] = 2,
            [thirdPart.PartId] = thirdPartToday,
        };

        Assert.Equal(expected, PrintScheduleService.CountKitsFinishedInShift([firstPart, secondPart, thirdPart],
            earlier, current, new Dictionary<Guid, long> { [firstPart.PartId] = carriedInStock },
            new Dictionary<Guid, long> { [firstPart.PartId] = alreadyAssembled }));
    }
}
