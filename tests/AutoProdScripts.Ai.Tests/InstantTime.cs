namespace AutoProdScripts.Ai.Tests;

/// <summary>Часы, в которых ожидание проходит сразу, но засчитывается.</summary>
public sealed class InstantTime : TimeProvider
{
    private readonly object _gate = new();
    private DateTimeOffset _now = new(2026, 12, 30, 6, 0, 0, TimeSpan.Zero);

    /// <summary>Сколько всего прождали.</summary>
    public TimeSpan Waited { get; private set; }

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime >= TimeSpan.Zero)
        {
            lock (_gate)
            {
                _now += dueTime;
                Waited += dueTime;
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new Fired();
    }

    private sealed class Fired : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
