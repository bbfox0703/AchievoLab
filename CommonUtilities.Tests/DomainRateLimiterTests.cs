using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;
using Xunit;

public class DomainRateLimiterTests
{
    [Fact]
    public async Task WaitAsync_CancelDuringDomainDelay_ReleasesSemaphore()
    {
        using var limiter = new DomainRateLimiter(maxConcurrentRequestsPerDomain: 1, baseDomainDelay: TimeSpan.FromMilliseconds(500), jitterSeconds: 0);
        limiter.RecordCall(new Uri("http://example.com"), success: true);

        await AssertCancelledWaitFreesTheSlot(limiter);
    }

    [Fact]
    public async Task WaitAsync_CancelDuringTokenDelay_ReleasesSemaphore()
    {
        using var limiter = new DomainRateLimiter(maxConcurrentRequestsPerDomain: 1, capacity: 1, fillRatePerSecond: 2, initialTokens: 0,
            baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0);

        await AssertCancelledWaitFreesTheSlot(limiter);
    }

    private static async Task AssertCancelledWaitFreesTheSlot(DomainRateLimiter limiter)
    {
        var uri = new Uri("http://example.com");
        using var cts = new CancellationTokenSource();

        var cancelled = limiter.WaitAsync(uri, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => cancelled);

        // Would wait forever if the only slot were still taken
        await limiter.WaitAsync(uri, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReleaseWithoutOutcome_FreesTheSlotAndKeepsTheDelay()
    {
        var type = typeof(GameImageCache).Assembly.GetType("CommonUtilities.DomainRateLimiter", true)!;
        var limiter = Activator.CreateInstance(type, new object[] { 1, 60d, 1d, 60d, TimeSpan.FromMilliseconds(1), 0d })!;
        var uri = new Uri("http://example.com");
        var waitMethod = type.GetMethod("WaitAsync", new[] { typeof(Uri), typeof(CancellationToken) })!;
        var field = type.GetField("_domainExtraDelay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var delays = (Dictionary<string, TimeSpan>)field.GetValue(limiter)!;

        await (Task)waitMethod.Invoke(limiter, new object[] { uri, CancellationToken.None })!;
        type.GetMethod("RecordCall")!.Invoke(limiter, new object?[] { uri, false, null });
        var delayAfterFailure = delays[uri.Host];

        await (Task)waitMethod.Invoke(limiter, new object[] { uri, CancellationToken.None })!;
        type.GetMethod("ReleaseWithoutOutcome")!.Invoke(limiter, new object[] { uri });

        Assert.Equal(delayAfterFailure, delays[uri.Host]);
        // The only slot is free again
        await ((Task)waitMethod.Invoke(limiter, new object[] { uri, CancellationToken.None })!).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void RecordCall_DelayDoesNotExceedCap()
    {
        var type = typeof(GameImageCache).Assembly.GetType("CommonUtilities.DomainRateLimiter", true)!;
        var limiter = Activator.CreateInstance(type, new object[] { 1, 60d, 1d, 60d, TimeSpan.FromSeconds(1), 0d })!;
        var uri = new Uri("http://example.com");
        var recordCall = type.GetMethod("RecordCall")!;

        for (int i = 0; i < 5; i++)
        {
            recordCall.Invoke(limiter, new object?[] { uri, false, null });
        }

        var field = type.GetField("_domainExtraDelay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var dict = (Dictionary<string, TimeSpan>)field.GetValue(limiter)!;
        Assert.True(dict.TryGetValue(uri.Host, out var delay));
        Assert.Equal(TimeSpan.FromSeconds(30), delay);

        recordCall.Invoke(limiter, new object[] { uri, false, TimeSpan.FromSeconds(60) });

        dict = (Dictionary<string, TimeSpan>)field.GetValue(limiter)!;
        Assert.True(dict.TryGetValue(uri.Host, out delay));
        Assert.Equal(TimeSpan.FromSeconds(30), delay);
    }

    [Fact]
    public async Task Success_ClearsTheExtraDelay()
    {
        using var limiter = new DomainRateLimiter(baseDomainDelay: TimeSpan.FromMilliseconds(1), jitterSeconds: 0);
        var uri = new Uri("http://example.com");
        limiter.RecordCall(uri, success: false, serverDelay: TimeSpan.FromSeconds(30));
        limiter.RecordCall(uri, success: true);

        await limiter.WaitAsync(uri, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task OneHostAtItsLimit_DoesNotHoldUpAnother()
    {
        using var limiter = new DomainRateLimiter(maxConcurrentRequestsPerDomain: 1, baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0);
        var busy = new Uri("http://busy.example.com");
        await limiter.WaitAsync(busy, CancellationToken.None);

        var second = limiter.WaitAsync(busy, CancellationToken.None);
        await limiter.WaitAsync(new Uri("http://other.example.com"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);

        limiter.RecordCall(busy, success: true);
        await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DownloadFinishingAfterDispose_DoesNotThrow()
    {
        var limiter = new DomainRateLimiter(baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0);
        var uri = new Uri("http://example.com");
        await limiter.WaitAsync(uri, CancellationToken.None);

        limiter.Dispose();

        limiter.RecordCall(uri, success: true);
        limiter.ReleaseWithoutOutcome(uri);
    }
}
