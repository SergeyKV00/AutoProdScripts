using AutoProdScripts.Core.Workspace;

namespace AutoProdScripts.Core.Tests;

public sealed class TabOrderTests
{
    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(true, 3, 2)]
    [InlineData(false, 0, 2)]
    [InlineData(false, 3, 3)]
    [InlineData(false, 9, 4)]
    public void PinnedStayBeforeOthers(bool pinned, int wanted, int expected) =>
        Assert.Equal(expected, TabOrder.Clamp([true, true, false, false], pinned, wanted));

    [Fact]
    public void PinnedFlagAndPinnedChainsSurviveNormalize()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var state = OpenTabsStore.Normalize(new OpenTabsState
        {
            Tabs =
            [
                new OpenTabState { ChainId = first, Pinned = true },
                new OpenTabState { ChainId = second, Pinned = true },
                new OpenTabState { Text = "SELECT 1", Pinned = true },
                new OpenTabState { ChainId = Guid.NewGuid() }
            ]
        });

        Assert.Equal(3, state.Tabs.Count);
        Assert.All(state.Tabs, t => Assert.True(t.Pinned));
        Assert.Equal(second, state.Tabs[1].ChainId);
    }
}
