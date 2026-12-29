using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyOwnGames.Services;
using Xunit;

namespace MyOwnGames.Tests
{
    public class RateLimiterServiceTests
    {
        private readonly JumpingClock _clock = new();

        [Fact]
        public async Task WaitAsync_MultipleConcurrentCalls_EnforcesMinimumInterval()
        {
            var options = new RateLimiterOptions
            {
                MaxCallsPerMinute = 100,
                JitterMinSeconds = 1.5,
                JitterMaxSeconds = 1.5
            };
            using var rateLimiter = new RateLimiterService(options, _clock);

            var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
            {
                await rateLimiter.WaitAsync();
                return _clock.Now;
            })).ToArray();

            var results = await Task.WhenAll(tasks);
            Array.Sort(results);

            // 1.5 seconds is below the enforced minimum of 5
            Assert.True(results[1] >= TimeSpan.FromSeconds(5));
            Assert.True(results[2] >= TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5) }, _clock.Waits);
        }

        [Fact]
        public async Task WaitAsync_UsesConfiguredJitterRange()
        {
            var options = new RateLimiterOptions
            {
                MaxCallsPerMinute = 100,
                JitterMinSeconds = 5,
                JitterMaxSeconds = 6
            };
            using var rateLimiter = new RateLimiterService(options, _clock);

            await rateLimiter.WaitAsync();
            Assert.Empty(_clock.Waits);
            await rateLimiter.WaitAsync();

            Assert.InRange(Assert.Single(_clock.Waits), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
        }

        [Fact]
        public async Task WaitSteamAsync_UsesSteamJitterRange()
        {
            var options = new RateLimiterOptions
            {
                MaxCallsPerMinute = 100,
                JitterMinSeconds = 5,
                JitterMaxSeconds = 6,
                SteamMaxCallsPerMinute = 100,
                SteamJitterMinSeconds = 6.5,
                SteamJitterMaxSeconds = 8
            };
            using var rateLimiter = new RateLimiterService(options, _clock);

            await rateLimiter.WaitSteamAsync();
            Assert.Empty(_clock.Waits);
            await rateLimiter.WaitSteamAsync();

            Assert.InRange(Assert.Single(_clock.Waits), TimeSpan.FromSeconds(6.5), TimeSpan.FromSeconds(8));
        }

        [Fact]
        public async Task WaitSteamAsync_CountsTheTimeSinceTheLastCall()
        {
            var options = new RateLimiterOptions { SteamJitterMinSeconds = 6, SteamJitterMaxSeconds = 6 };
            using var rateLimiter = new RateLimiterService(options, _clock);

            await rateLimiter.WaitSteamAsync();
            _clock.Advance(TimeSpan.FromSeconds(4));
            await rateLimiter.WaitSteamAsync();
            _clock.Advance(TimeSpan.FromSeconds(7));
            await rateLimiter.WaitSteamAsync();

            Assert.Equal(new[] { TimeSpan.FromSeconds(2) }, _clock.Waits);
        }

        [Fact]
        public async Task WaitSteamAsync_StopsWaitingWhenCancelled()
        {
            using var rateLimiter = new RateLimiterService(
                new RateLimiterOptions { SteamJitterMinSeconds = 3600, SteamJitterMaxSeconds = 3600 });
            using var cts = new CancellationTokenSource();

            await rateLimiter.WaitSteamAsync(cts.Token);
            var second = rateLimiter.WaitSteamAsync(cts.Token);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }
    }
}
