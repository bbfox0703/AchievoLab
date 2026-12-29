using System;
using System.Collections.Generic;
using System.Threading;

/// <summary>A clock that jumps ahead instead of waiting, and records how long it was asked to wait.</summary>
internal sealed class JumpingClock : TimeProvider
{
    private long _ticks;

    public List<TimeSpan> Waits { get; } = new();

    public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (Waits)
        {
            Waits.Add(dueTime);
        }
        Advance(dueTime);
        return base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
