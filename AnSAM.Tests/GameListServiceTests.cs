using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnSAM.Services;
using Xunit;

[Collection(nameof(GameListService))]
public class GameListServiceTests : IDisposable
{
    private const string GoodXml = "<games><game>1</game><game>2</game></games>";
    private const string OldCacheXml = "<games><game>10</game></games>";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"GameListServiceTests_{Guid.NewGuid()}");
    private string CachePath => Path.Combine(_dir, "games.xml");

    public GameListServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    public static TheoryData<string, Func<HttpContent>> UnusableReplies => new()
    {
        { "HTML page", () => new StringContent("<!DOCTYPE html><html><body>Sign in</body></html>") },
        { "XML without games", () => new StringContent("<html><body>Moved</body></html>") },
        { "truncated XML", () => new StringContent("<games><game>1</game><ga") },
        { "more than 4 MB", () => new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]) },
        { "connection lost", () => new StreamContent(new ScriptedStream(_ => throw new HttpIOException(HttpRequestError.ResponseEnded))) },
    };

    [Theory]
    [MemberData(nameof(UnusableReplies), DisableDiscoveryEnumeration = true)]
    public async Task UnusableReply_FallsBackToExpiredCacheAndKeepsIt(string reply, Func<HttpContent> createContent)
    {
        WriteCache(OldCacheXml, age: TimeSpan.FromDays(1));
        using var http = new HttpClient(new StubHandler(createContent));

        await GameListService.LoadAsync(_dir, http);

        Assert.True(GameListService.Games.Select(g => g.Id).SequenceEqual(new[] { 10 }), reply);
        Assert.Equal(OldCacheXml, File.ReadAllText(CachePath));
    }

    [Theory]
    [MemberData(nameof(UnusableReplies), DisableDiscoveryEnumeration = true)]
    public async Task UnusableReply_WithoutFallback_ThrowsDownloadException(string reply, Func<HttpContent> createContent)
    {
        using var http = new HttpClient(new StubHandler(createContent));

        // The caller moves on to its other sources only for this exception type
        await Assert.ThrowsAsync<GameListDownloadException>(() => GameListService.LoadAsync(_dir, http));
        Assert.False(File.Exists(CachePath), reply);
    }

    [Theory]
    [InlineData("<games><game>1</ga")]
    [InlineData("<games />")]
    public async Task DamagedFreshCache_IsDownloadedAgain(string cachedXml)
    {
        WriteCache(cachedXml, age: TimeSpan.Zero);
        using var http = new HttpClient(new StubHandler(() => new StringContent(GoodXml)));

        await GameListService.LoadAsync(_dir, http);

        Assert.Equal(new[] { 1, 2 }, GameListService.Games.Select(g => g.Id));
        Assert.Equal(GoodXml, File.ReadAllText(CachePath));
    }

    [Fact]
    public async Task UnusableEntries_AreSkippedAndTheRestIsRead()
    {
        const string xml = "<games><game>1</game><game type=\"demo\"> 2 </game><game></game><game>abc</game>\n" +
                           "  <game>0</game> <game>-5</game><game>99999999999</game><!-- note --><game>3</game></games>";
        using var http = new HttpClient(new StubHandler(() => new StringContent(xml)));

        await GameListService.LoadAsync(_dir, http);

        Assert.Equal(new[] { 1, 2, 3 }, GameListService.Games.Select(g => g.Id));
    }

    [Fact]
    public async Task FreshCache_IsUsedWithoutDownloading()
    {
        WriteCache(OldCacheXml, age: TimeSpan.Zero);
        using var http = new HttpClient(new StubHandler(() => throw new InvalidOperationException("must not download")));

        await GameListService.LoadAsync(_dir, http);

        Assert.Equal(10, Assert.Single(GameListService.Games).Id);
    }

    [Fact]
    public async Task StalledBody_FallsBackToCache()
    {
        WriteCache(OldCacheXml, age: TimeSpan.FromDays(1));
        var clock = new ManualClock();
        var body = new ScriptedStream(async (_, token) =>
        {
            // No data arrives; only the stall timeout can end this read
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.True(token.IsCancellationRequested);
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        });
        using var http = new HttpClient(new StubHandler(() => new StreamContent(body)));

        await GameListService.LoadAsync(_dir, http, clock);

        Assert.Equal(10, Assert.Single(GameListService.Games).Id);
    }

    [Fact]
    public async Task SlowBodyThatKeepsArriving_IsNotAborted()
    {
        var clock = new ManualClock();
        var remaining = new Queue<byte>(Encoding.UTF8.GetBytes(GoodXml));
        var body = new ScriptedStream((buffer, token) =>
        {
            // One byte every 20 seconds: far longer than the timeout in total, never stalled
            clock.Advance(TimeSpan.FromSeconds(20));
            token.ThrowIfCancellationRequested();
            if (!remaining.TryDequeue(out var next)) return Task.FromResult(0);
            buffer.Span[0] = next;
            return Task.FromResult(1);
        });
        using var http = new HttpClient(new StubHandler(() => new StreamContent(body)));

        await GameListService.LoadAsync(_dir, http, clock);

        Assert.Equal(new[] { 1, 2 }, GameListService.Games.Select(g => g.Id));
    }

    private void WriteCache(string xml, TimeSpan age)
    {
        File.WriteAllText(CachePath, xml);
        File.SetLastWriteTimeUtc(CachePath, DateTime.UtcNow - age);
    }

    private sealed class StubHandler(Func<HttpContent> createContent) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = createContent() });
    }

    private sealed class ScriptedStream(Func<Memory<byte>, CancellationToken, Task<int>> read) : Stream
    {
        public ScriptedStream(Func<Memory<byte>, int> read) : this((buffer, _) => Task.FromResult(read(buffer))) { }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            await read(buffer, cancellationToken);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Runs one-shot timers when the test moves the time forward.
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = new();
        private TimeSpan _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.ToArray())
            {
                timer.FireIfDue();
            }
        }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan? _dueAt;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }

            public void FireIfDue()
            {
                if (_dueAt == null || _dueAt > clock._now) return;
                _dueAt = null;
                callback(state);
            }

            public void Dispose() => _dueAt = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
