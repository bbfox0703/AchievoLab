using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;
using Xunit;

namespace CommonUtilities.Tests
{
    /// <summary>
    /// Tests for the cross-process file lock.
    /// </summary>
    public class CrossProcessFileLockTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _target;

        public CrossProcessFileLockTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"CrossProcessFileLockTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _target = Path.Combine(_dir, "data.xml");
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort cleanup */ }
        }

        /// <summary>
        /// Dispose used to set _disposed before calling Release, and Release started with
        /// `if (_disposed) return;` — so `using var fileLock = ...` never actually released
        /// anything and the lock file handle stayed open for the life of the process.
        /// </summary>
        [Fact]
        public void DisposeReleasesTheLock()
        {
            using (var first = new CrossProcessFileLock(_target))
            {
                Assert.True(first.TryAcquire(TimeSpan.FromSeconds(1)));
            }

            using var second = new CrossProcessFileLock(_target);
            Assert.True(second.TryAcquire(TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public void DisposeDeletesTheLockFile()
        {
            var lockFile = _target + ".lock";

            using (var fileLock = new CrossProcessFileLock(_target))
            {
                Assert.True(fileLock.TryAcquire(TimeSpan.FromSeconds(1)));
                Assert.True(File.Exists(lockFile));
            }

            Assert.False(File.Exists(lockFile));
        }

        [Fact]
        public void SecondHolderTimesOutWhileTheFirstHoldsTheLock()
        {
            using var held = new CrossProcessFileLock(_target);
            Assert.True(held.TryAcquire(TimeSpan.FromSeconds(1)));

            using var contender = new CrossProcessFileLock(_target);
            Assert.False(contender.TryAcquire(TimeSpan.FromMilliseconds(200)));
        }

        [Fact]
        public void ReleaseIsIdempotent()
        {
            using var fileLock = new CrossProcessFileLock(_target);
            Assert.True(fileLock.TryAcquire(TimeSpan.FromSeconds(1)));

            fileLock.Release();
            fileLock.Release();

            Assert.True(fileLock.TryAcquire(TimeSpan.FromSeconds(1)));
        }

        /// <summary>
        /// The whole reason the Mutex was removed: acquiring on one thread and releasing on
        /// another is exactly what TryAcquireAsync does after resuming from an await, and a Mutex
        /// may only be released by the thread that took it.
        /// </summary>
        [Fact]
        public void CanBeAcquiredAndReleasedOnDifferentThreads()
        {
            using var fileLock = new CrossProcessFileLock(_target);

            // A dedicated thread, joined before this one releases. Task.Run is free to hand both
            // halves to the same pool thread, which made this test fail at random.
            var acquired = false;
            var acquirer = new Thread(() => acquired = fileLock.TryAcquire(TimeSpan.FromSeconds(1)));
            acquirer.Start();
            acquirer.Join();
            Assert.True(acquired);

            fileLock.Release();

            // Releasing from the other thread really worked, so it can be taken again.
            Assert.True(fileLock.TryAcquire(TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public async Task TryAcquireAsyncSucceedsWhenUncontended()
        {
            using var fileLock = new CrossProcessFileLock(_target);

            Assert.True(await fileLock.TryAcquireAsync(TimeSpan.FromSeconds(2)));
        }

        [Fact]
        public async Task TryAcquireAsyncReturnsFalseWhenCancelled()
        {
            using var held = new CrossProcessFileLock(_target);
            Assert.True(held.TryAcquire(TimeSpan.FromSeconds(1)));

            using var contender = new CrossProcessFileLock(_target);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            Assert.False(await contender.TryAcquireAsync(TimeSpan.FromSeconds(30), cts.Token));
        }

        /// <summary>
        /// TimeSpan.Zero is also default(TimeSpan), which used to stand for "30 seconds".
        /// </summary>
        [Fact]
        public async Task ZeroTimeoutMakesASingleAttempt()
        {
            using var held = new CrossProcessFileLock(_target);
            Assert.True(held.TryAcquire(TimeSpan.FromSeconds(1)));

            using var contender = new CrossProcessFileLock(_target);

            var attempt = contender.TryAcquireAsync(TimeSpan.Zero);
            Assert.True(attempt.IsCompleted);
            Assert.False(await attempt);

            var stopwatch = Stopwatch.StartNew();
            Assert.False(contender.TryAcquire(TimeSpan.Zero));
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task InfiniteTimeoutWaitsUntilTheLockIsReleased()
        {
            using var held = new CrossProcessFileLock(_target);
            Assert.True(held.TryAcquire(TimeSpan.FromSeconds(1)));

            using var contender = new CrossProcessFileLock(_target);
            var waiting = contender.TryAcquireAsync(Timeout.InfiniteTimeSpan);
            Assert.False(waiting.IsCompleted);

            held.Release();
            Assert.True(await waiting);
        }

        [Fact]
        public async Task InfiniteTimeoutCanBeCancelled()
        {
            using var held = new CrossProcessFileLock(_target);
            Assert.True(held.TryAcquire(TimeSpan.FromSeconds(1)));

            using var contender = new CrossProcessFileLock(_target);
            using var cts = new CancellationTokenSource();
            var waiting = contender.TryAcquireAsync(Timeout.InfiniteTimeSpan, cts.Token);
            Assert.False(waiting.IsCompleted);

            cts.Cancel();
            Assert.False(await waiting);
        }

        [Fact]
        public async Task Handles_ReportWhetherTheyHoldTheLockAndReleaseIt()
        {
            using var first = new CrossProcessFileLock(_target);
            using var second = new CrossProcessFileLock(_target);

            using (var held = first.AcquireHandle(TimeSpan.FromSeconds(1)))
            {
                Assert.True(held.IsAcquired);

                await using (var refused = await second.AcquireHandleAsync(TimeSpan.Zero, TestContext.Current.CancellationToken))
                {
                    Assert.False(refused.IsAcquired);
                }

                // Disposing the refused handle has not released someone else's lock
                Assert.False(second.TryAcquire(TimeSpan.Zero));
            }

            // Disposing the held one has released its own
            using var next = second.AcquireHandle(TimeSpan.FromSeconds(5));
            Assert.True(next.IsAcquired);
        }

        [Fact]
        public void TryAcquire_AfterDispose_Throws()
        {
            var fileLock = new CrossProcessFileLock(_target);
            fileLock.Dispose();
            Assert.Throws<ObjectDisposedException>(() => fileLock.TryAcquire(TimeSpan.Zero));
        }
    }
}
