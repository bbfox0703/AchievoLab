using System;
using System.Threading;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    public class TimerExtensionsTests
    {
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        [Fact]
        public void DisposeAndWait_ReturnsAfterTheRunningCallback()
        {
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool finished = false;
            var timer = new Timer(_ =>
            {
                started.Set();
                release.Wait(Long);
                Thread.Sleep(50);
                Volatile.Write(ref finished, true);
            }, null, 0, Timeout.Infinite);
            Assert.True(started.Wait(Long));

            release.Set();

            Assert.True(timer.DisposeAndWait(Long, "test"));
            Assert.True(Volatile.Read(ref finished));
        }

        [Fact]
        public void DisposeAndWait_GivesUpOnACallbackThatHangs()
        {
            using var started = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var ended = new ManualResetEventSlim();
            var timer = new Timer(_ =>
            {
                started.Set();
                release.Wait(Long);
                ended.Set();
            }, null, 0, Timeout.Infinite);
            Assert.True(started.Wait(Long));

            Assert.False(timer.DisposeAndWait(TimeSpan.FromMilliseconds(50), "test"));

            release.Set();
            Assert.True(ended.Wait(Long));
        }

        [Fact]
        public void DisposeAndWait_OnADisposedTimer_ReturnsAtOnce()
        {
            var timer = new Timer(_ => { });
            timer.Dispose();
            Assert.True(timer.DisposeAndWait(Long, "test"));
        }
    }
}
