using ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

namespace ProjectWarehouse.Server.Tests.Features.PrintPlanning;

public class FlashForgeQueueTests
{
    [Fact]
    public void EmptyQueueHasNoSelection() =>
        Assert.Equal(-1, FlashForgeMonitor.SelectPending([], 0));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    public void CachedStartCannotStarveHead(int bypasses, int expected) =>
        Assert.Equal(expected, FlashForgeMonitor.SelectPending([false, true, true], bypasses));

    [Fact]
    public void CachedHeadKeepsItsPlace() =>
        Assert.Equal(0, FlashForgeMonitor.SelectPending([true, true], 0));
}
