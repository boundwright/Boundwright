namespace Boundwright.Telegram.Tests;

/// <summary>
/// A <see cref="TimeProvider"/> whose timers fire immediately and record the requested delay. It lets a
/// test prove the poller asked for its configured backoff without spending that time.
/// </summary>
public sealed class ImmediateTimeProvider : TimeProvider
{
    public List<TimeSpan> Delays { get; } = [];

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        Delays.Add(dueTime);
        callback(state);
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
