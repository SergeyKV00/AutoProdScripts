using AutoProdScripts.Core.Diagnostics;
using AutoProdScripts.Core.Workspace;
using Xunit;

namespace AutoProdScripts.Core.Tests;

public class ActivityLogTests
{
    [Fact]
    public void KeepsOrderAndReturnsOnlyNewEntries()
    {
        var log = new ActivityLog();
        var changes = 0;
        log.Changed += () => changes++;
        log.Action("первое");
        log.SystemQuery("второе", "SELECT 1");

        var all = log.After(0);

        Assert.Equal(["первое", "второе"], all.Select(e => e.Message));
        Assert.Equal(ActivityKind.SystemQuery, all[1].Kind);
        Assert.Equal("SELECT 1", all[1].Details);
        Assert.Equal("второе", Assert.Single(log.After(all[0].Id)).Message);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void DropsOldestBeyondCapacityAndClears()
    {
        var log = new ActivityLog();
        for (var i = 0; i < ActivityLog.Capacity + 5; i++)
            log.Action(i.ToString());

        var all = log.After(0);
        Assert.Equal(ActivityLog.Capacity, all.Count);
        Assert.Equal("5", all[0].Message);

        log.Clear();
        Assert.Empty(log.After(0));
    }

    [Fact]
    public void TargetNeverContainsCredentials()
    {
        var target = ActivityLog.Target("Server=srv01;Database=Demo;User ID=fakeuser;Password=fake-secret");

        Assert.Equal("srv01 · Demo", target);
        Assert.Equal("сервер", ActivityLog.Target("это не строка подключения"));
    }

    [Fact]
    public void LogPanelStateIsKeptAndBounded()
    {
        var state = ExplorerStateStore.Normalize(new ExplorerState { LogsVisible = true, LogsHeight = 5 });

        Assert.True(state.LogsVisible);
        Assert.Equal(80, state.LogsHeight);
        Assert.False(new ExplorerState().LogsVisible);
    }
}
