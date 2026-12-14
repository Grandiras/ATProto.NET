namespace ATProtoNet.Tests.TestSupport;

/// <summary>A clock whose timers fire at once, recording each delay asked for and moving on by it.</summary>
/// <remarks>Code that retries for days runs to its end in no time, and sees the days pass.</remarks>
internal sealed class InstantTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private TimeSpan _skipped;

    public List<TimeSpan> Delays { get; } = [];

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return base.GetUtcNow() + _skipped;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            lock (_gate)
            {
                Delays.Add(dueTime);
                _skipped += dueTime;
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new NoopTimer();
    }

    private sealed class NoopTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
