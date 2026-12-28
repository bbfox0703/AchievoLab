using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;
using Xunit;

public class StoreApiThrottleTests
{
    /// <summary>A clock that jumps ahead instead of waiting, and records how long it was asked to wait.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private long _ticks;

        public List<TimeSpan> Waits { get; } = new();

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Add(dueTime);
            Advance(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    [Fact]
    public async Task CallsAreSpacedByTheMinimumInterval()
    {
        var clock = new JumpingClock();
        var interval = TimeSpan.FromMilliseconds(250);
        var throttle = new StoreApiThrottle(interval, clock);

        Assert.True(await throttle.WaitAsync(CancellationToken.None));
        Assert.True(await throttle.WaitAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await throttle.WaitAsync(CancellationToken.None));

        Assert.Equal(new[] { interval }, clock.Waits);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(1, 5)]
    [InlineData(20, 20)]
    [InlineData(600, 60)]
    public async Task RefusalBlocksCalls_ForRetryAfterWithinLimits(int? retryAfterMinutes, int expectedMinutes)
    {
        var clock = new JumpingClock();
        var throttle = new StoreApiThrottle(TimeSpan.Zero, clock);

        throttle.ReportRefused(retryAfterMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null);

        clock.Advance(TimeSpan.FromMinutes(expectedMinutes) - TimeSpan.FromSeconds(1));
        Assert.True(throttle.IsBlocked);
        Assert.False(await throttle.WaitAsync(CancellationToken.None));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(throttle.IsBlocked);
        Assert.True(await throttle.WaitAsync(CancellationToken.None));
    }
}
