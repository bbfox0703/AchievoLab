using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Linq;
using System.Reflection;
using CommonUtilities;
using Xunit;

public class GameImageCacheTests : IDisposable
{
    private readonly string _baseCacheDir;
    private readonly string _trackerDir;
    private readonly GameImageCache _cache;
    private readonly ImageFailureTrackingService _tracker;

    public GameImageCacheTests()
    {
        _baseCacheDir = Path.Combine(Path.GetTempPath(), "GameImageCacheTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_baseCacheDir);
        // The parameterless tracker writes to the real %LOCALAPPDATA%\AchievoLab failure log.
        _trackerDir = Path.Combine(_baseCacheDir, "data");
        _tracker = new ImageFailureTrackingService(_trackerDir);
        _cache = new GameImageCache(_baseCacheDir, _tracker);
    }

    public void Dispose()
    {
        try { Directory.Delete(_baseCacheDir, true); }
        catch
        {
            // Ignore cleanup failures in test teardown
        }
    }

    public static IEnumerable<object[]> ValidHeaders()
    {
        yield return new object[] { "bmp", new byte[] { 0x42, 0x4D, 0, 0, 0, 0 } };
        yield return new object[] { "ico", new byte[] { 0x00, 0x00, 0x01, 0x00, 0, 0 } };
        yield return new object[] { "avif", new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66 } };
    }

    [Theory]
    [MemberData(nameof(ValidHeaders))]
    public async Task ValidCachedImageIsUsed(string ext, byte[] data)
    {
        var language = "english";
        var id = Random.Shared.Next(100000, 200000);
        var cacheDir = Path.Combine(_baseCacheDir, language);
        Directory.CreateDirectory(cacheDir);
        var path = Path.Combine(cacheDir, $"{id}.{ext}");
        await File.WriteAllBytesAsync(path, data);
        var uri = new Uri($"http://example.invalid/{id}.{ext}");
        var result = await _cache.GetImagePathAsync(id.ToString(), uri, language, id);
        Assert.Equal(path, result.Path);
        Assert.False(result.Downloaded);
    }

    [Fact]
    public async Task ProgressCountsCachedImages()
    {
        _cache.ResetProgress();
        var events = new List<(int completed, int total)>();
        void Handler(int c, int t) => events.Add((c, t));
        _cache.ProgressChanged += Handler;
        try
        {
            var language = "english";
            var cacheDir = Path.Combine(_baseCacheDir, language);
            Directory.CreateDirectory(cacheDir);
            var cachedId = Random.Shared.Next(200001, 300000);
            var cachedPath = Path.Combine(cacheDir, $"{cachedId}.png");
            await File.WriteAllBytesAsync(cachedPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 });
            await _cache.GetImagePathAsync(cachedId.ToString(), new Uri($"http://example.invalid/{cachedId}.png"), language, cachedId);

            int port;
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                port = ((IPEndPoint)l.LocalEndpoint).Port;
            }
            var prefix = $"http://localhost:{port}/";
            using var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            var serverTask = Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync();
                var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
                ctx.Response.ContentType = "image/png";
                ctx.Response.ContentLength64 = data.Length;
                await ctx.Response.OutputStream.WriteAsync(data);
                ctx.Response.Close();
                listener.Stop();
            });

            var downloadId = cachedId + 1;
            var result = await _cache.GetImagePathAsync(downloadId.ToString(), new Uri(prefix + "icon.png"), language, downloadId);
            await serverTask;
            Assert.True(result.Downloaded);
        }
        finally
        {
            _cache.ProgressChanged -= Handler;
        }

        Assert.Equal(new (int, int)[] { (1, 1), (1, 2), (2, 2) }, events.ToArray());
    }

    [Fact]
    public void ProgressChangedHandlerExceptionIsSwallowed()
    {
        _cache.ResetProgress();
        void Handler(int c, int t) => throw new InvalidOperationException();
        _cache.ProgressChanged += Handler;
        try
        {
            var ex = Record.Exception(() => _cache.ResetProgress());
            Assert.Null(ex);
        }
        finally
        {
            _cache.ProgressChanged -= Handler;
        }
    }

    [Theory]
    [InlineData("english")]
    [InlineData("spanish")]
    public async Task InvalidDownloadIsIgnored(string language)
    {
        var id = Random.Shared.Next(300001, 400000);
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var data = new byte[] { 1, 2, 3, 4 };
            ctx.Response.ContentType = "text/plain";
            ctx.Response.ContentLength64 = data.Length;
            await ctx.Response.OutputStream.WriteAsync(data);
            ctx.Response.Close();
            listener.Stop();
        });

        var result = await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "bad.png"), language, id);
        await serverTask;
        Assert.Equal(string.Empty, result.Path);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_baseCacheDir, language), $"{id}.*"));
        _tracker.RemoveFailedRecord(id, language);
    }

    [Fact]
    public async Task FailedDownloadReturnsEmptyPath()
    {
        var language = "english";
        var id = Random.Shared.Next(400001, 500000);
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
            listener.Stop();
        });

        var result = await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "missing.png"), language, id);
        await serverTask;

        Assert.Equal(string.Empty, result.Path);
        Assert.False(result.Downloaded);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_baseCacheDir, language), $"{id}.*"));
        _tracker.RemoveFailedRecord(id, language);
    }

    [Fact]
    public async Task CancelledDownloadReturnsEmptyPath()
    {
        var language = "english";
        var id = Random.Shared.Next(5000000, 6000000);
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            requestArrived.SetResult();
            await clientReturned.Task; // hold the connection until the cancelled call has returned
            try { ctx.Response.StatusCode = 200; ctx.Response.Close(); }
            catch (HttpListenerException) { /* the client has already hung up */ }
            listener.Stop();
        });

        using var cts = new CancellationTokenSource();
        var downloadTask = _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "slow.png"), language, id, cts.Token);
        await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        cts.Cancel();
        var result = await downloadTask;
        clientReturned.SetResult();
        Assert.Equal(string.Empty, result.Path);
        Assert.False(result.Downloaded);
        await serverTask;
    }

    [Fact]
    public async Task CancelledDownloadReleasesConcurrency()
    {
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        using var cache = new GameImageCache(_baseCacheDir, _tracker, maxConcurrency: 1, maxConcurrentRequestsPerDomain: 1, baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0);
        using var cts = new CancellationTokenSource();
        var limit = TimeSpan.FromSeconds(30);

        // Cancel only once the server has the request. After a fixed time instead, a busy machine
        // cancels before it is sent, and the server then takes the second request for the first.
        var slow = cache.GetImagePathAsync("slow", new Uri(prefix + "slow"), "english", null, cts.Token);
        var neverAnswered = await listener.GetContextAsync().WaitAsync(limit);
        cts.Cancel();
        Assert.False((await slow.WaitAsync(limit)).Downloaded);

        var fast = cache.GetImagePathAsync("fast", new Uri(prefix + "fast"), "english", null);
        var context = await listener.GetContextAsync().WaitAsync(limit);
        Assert.Equal("/fast", context.Request.Url!.AbsolutePath);
        var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
        context.Response.ContentType = "image/png";
        context.Response.ContentLength64 = data.Length;
        await context.Response.OutputStream.WriteAsync(data);
        context.Response.Close();

        Assert.True((await fast.WaitAsync(limit)).Downloaded);
        neverAnswered.Response.Abort();
    }

    [Fact]
    public async Task RateLimiterDelayIsConfigurable()
    {
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var requestTimes = new List<DateTime>();
        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var ctx = await listener.GetContextAsync();
                requestTimes.Add(DateTime.UtcNow);
                var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
                ctx.Response.ContentType = "image/png";
                ctx.Response.ContentLength64 = data.Length;
                await ctx.Response.OutputStream.WriteAsync(data);
                ctx.Response.Close();
            }
            listener.Stop();
        });

        using var cache = new GameImageCache(_baseCacheDir, _tracker, baseDomainDelay: TimeSpan.FromMilliseconds(100), jitterSeconds: 0);

        var id1 = Random.Shared.Next(1000000, 2000000);
        var id2 = id1 + 1;
        await cache.GetImagePathAsync("delay1", new Uri(prefix + "1.png"), "english", id1);
        await cache.GetImagePathAsync("delay2", new Uri(prefix + "2.png"), "english", id2);

        await serverTask;

        Assert.Equal(2, requestTimes.Count);
        var interval = requestTimes[1] - requestTimes[0];
        Assert.InRange(interval.TotalMilliseconds, 100, 10_000);
        _tracker.RemoveFailedRecord(id1, "english");
        _tracker.RemoveFailedRecord(id2, "english");
    }

    [Fact]
    public async Task SkipsAndRetriesBasedOnFailureLog()
    {
        var language = "english";
        var id = Random.Shared.Next(500001, 600000);
        _tracker.RecordFailedDownload(id, language);

        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var contextTask = listener.GetContextAsync();
        var skipResult = await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "icon.png"), language, id);
        await Task.Delay(200);
        Assert.False(contextTask.IsCompleted);
        listener.Stop();
        Assert.Equal(string.Empty, skipResult.Path);

        var doc = XDocument.Load(_tracker.GetXmlFilePath());
        var game = doc.Root?.Elements("Game").FirstOrDefault(g => (int?)g.Attribute("AppId") == id);
        var lang = game?.Elements("Language").FirstOrDefault(l => l.Attribute("Code")?.Value == language);
        lang?.SetAttributeValue("LastFailed", DateTime.Now.AddDays(-20).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        doc.Save(_tracker.GetXmlFilePath());

        using var listener2 = new HttpListener();
        listener2.Prefixes.Add(prefix);
        listener2.Start();
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener2.GetContextAsync();
            var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
            ctx.Response.ContentType = "image/png";
            ctx.Response.ContentLength64 = data.Length;
            await ctx.Response.OutputStream.WriteAsync(data);
            ctx.Response.Close();
            listener2.Stop();
        });

        var retryResult = await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "icon.png"), language, id);
        await serverTask;
        Assert.True(retryResult.Downloaded);
        Assert.False(_tracker.ShouldSkipDownload(id, language));
        _tracker.RemoveFailedRecord(id, language);
    }

    [Theory]
    [InlineData("english")]
    [InlineData("french")]
    public void CreatesLanguageSpecificDirectory(string language)
    {
        var cacheDir = Path.Combine(_baseCacheDir, language);
        if (Directory.Exists(cacheDir))
        {
            Directory.Delete(cacheDir, true);
        }
        _cache.TryGetCachedPath("abc", language);
        Assert.True(Directory.Exists(cacheDir));
    }

    [Theory]
    [InlineData("english")]
    public void ReusesLanguageSpecificDirectory(string language)
    {
        var cacheDir = Path.Combine(_baseCacheDir, language);
        Directory.CreateDirectory(cacheDir);
        var sentinel = Path.Combine(cacheDir, "sentinel.txt");
        File.WriteAllText(sentinel, "sentinel");
        _cache.TryGetCachedPath("def", language);
        Assert.True(File.Exists(sentinel));
    }

    [Fact]
    public async Task CacheIsLanguageSpecific()
    {
        var id = Random.Shared.Next(700001, 800000);
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
            ctx.Response.ContentType = "image/png";
            ctx.Response.ContentLength64 = data.Length;
            await ctx.Response.OutputStream.WriteAsync(data);
            ctx.Response.Close();
            listener.Stop();
        });

        await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "icon.png"), "english", id);
        await serverTask;

        var other = _cache.TryGetCachedPath(id.ToString(), "spanish", checkEnglishFallback: false);
        Assert.Null(other);
    }

    [Fact]
    public async Task NonEnglishDownloadDoesNotPopulateEnglishCache()
    {
        var id = Random.Shared.Next(800001, 900000);
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }
        var prefix = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0 };
            ctx.Response.ContentType = "image/png";
            ctx.Response.ContentLength64 = data.Length;
            await ctx.Response.OutputStream.WriteAsync(data);
            ctx.Response.Close();
            listener.Stop();
        });

        var result = await _cache.GetImagePathAsync(id.ToString(), new Uri(prefix + "icon.png"), "spanish", id);
        await serverTask;
        Assert.True(result.Downloaded);

        var englishFiles = Directory.EnumerateFiles(Path.Combine(_baseCacheDir, "english"), $"{id}.*");
        Assert.Empty(englishFiles);
        _tracker.RemoveFailedRecord(id, "spanish");
    }

    [Fact]
    public async Task RetryAfterDelaysNextRequest()
    {
        using var cache = new GameImageCache(_baseCacheDir, _tracker, baseDomainDelay: TimeSpan.FromMilliseconds(10), jitterSeconds: 0);
        var httpField = typeof(GameImageCache).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var responses = new[]
        {
            new HttpResponseMessage((HttpStatusCode)429)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(200)) }
            },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x89,0x50,0x4E,0x47,0,0,0,0 })
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("image/png") }
                }
            }
        };
        var handler = new QueueMessageHandler(responses);
        var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept", "image/webp,image/avif,image/apng,image/svg+xml,image/*,*/*;q=0.8");
        httpField.SetValue(cache, client);

        var uri = new Uri("http://example.com/test.png");
        await cache.GetImagePathAsync("1", uri, "english");

        var sw = Stopwatch.StartNew();
        await cache.GetImagePathAsync("2", uri, "english");
        sw.Stop();
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task ConsecutiveForbiddenIncreasesDelay()
    {
        using var cache = new GameImageCache(_baseCacheDir, _tracker, baseDomainDelay: TimeSpan.FromMilliseconds(50), jitterSeconds: 0);
        var httpField = typeof(GameImageCache).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var responses = new[]
        {
            new HttpResponseMessage(HttpStatusCode.Forbidden),
            new HttpResponseMessage(HttpStatusCode.Forbidden),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x89,0x50,0x4E,0x47,0,0,0,0 })
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("image/png") }
                }
            }
        };
        var handler = new QueueMessageHandler(responses);
        var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept", "image/webp,image/avif,image/apng,image/svg+xml,image/*,*/*;q=0.8");
        httpField.SetValue(cache, client);

        var uri = new Uri("http://example.com/test2.png");
        await cache.GetImagePathAsync("a", uri, "english");

        var rateLimiterField = typeof(GameImageCache).GetField("_rateLimiter", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var rateLimiter = rateLimiterField.GetValue(cache)!;
        var extraField = rateLimiter.GetType().GetField("_domainExtraDelay", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var dict = (System.Collections.IDictionary)extraField.GetValue(rateLimiter)!;
        Assert.True(dict.Contains(uri.Host));
        var delay = (TimeSpan)dict[uri.Host]!;
        Assert.True(delay >= TimeSpan.FromMilliseconds(100));

        await cache.GetImagePathAsync("b", uri, "english");
        dict = (System.Collections.IDictionary)extraField.GetValue(rateLimiter)!;
        Assert.True(dict.Contains(uri.Host));
        delay = (TimeSpan)dict[uri.Host]!;
        Assert.True(delay >= TimeSpan.FromMilliseconds(200));

        var sw = Stopwatch.StartNew();
        await cache.GetImagePathAsync("c", uri, "english");
        sw.Stop();
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(250));

        dict = (System.Collections.IDictionary)extraField.GetValue(rateLimiter)!;
        Assert.False(dict.Contains(uri.Host));
    }

    [Fact]
    public async Task NotFoundDoesNotIncreaseRateLimiterDelay()
    {
        using var cache = new GameImageCache(_baseCacheDir, _tracker, baseDomainDelay: TimeSpan.FromMilliseconds(10), jitterSeconds: 0);
        var httpField = typeof(GameImageCache).GetField("_http", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var responses = new[]
        {
            new HttpResponseMessage(HttpStatusCode.NotFound)
        };
        var handler = new QueueMessageHandler(responses);
        var client = new HttpClient(handler);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Add("Accept", "image/webp,image/avif,image/apng,image/svg+xml,image/*,*/*;q=0.8");
        httpField.SetValue(cache, client);

        var uri = new Uri("http://example.com/missing.png");
        var result = await cache.GetImagePathAsync("z", uri, "english");
        Assert.Equal(string.Empty, result.Path);
        Assert.False(result.Downloaded);

        var rateLimiterField = typeof(GameImageCache).GetField("_rateLimiter", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var rateLimiter = rateLimiterField.GetValue(cache)!;

        var extraField = rateLimiter.GetType().GetField("_domainExtraDelay", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var extraDict = (System.Collections.IDictionary)extraField.GetValue(rateLimiter)!;
        Assert.False(extraDict.Contains(uri.Host));

        var failureField = rateLimiter.GetType().GetField("_failureCounts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var failDict = (System.Collections.IDictionary)failureField.GetValue(rateLimiter)!;
        Assert.False(failDict.Contains(uri.Host));
    }

    private GameImageCache CreateStubbedCache(StubImageServer server, TimeSpan? baseDomainDelay = null) =>
        new(_baseCacheDir, _tracker, baseDomainDelay: baseDomainDelay ?? TimeSpan.Zero, jitterSeconds: 0,
            httpClient: new HttpClient(server), disposeHttpClient: true);

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task HttpErrorStatusIsReported(HttpStatusCode status)
    {
        var server = new StubImageServer();
        server.ServeImages(_ => new HttpResponseMessage(status)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7)) }
        });
        using var cache = CreateStubbedCache(server);

        var result = await cache.GetImagePathAsync("1", new Uri("http://example.com/1.png"));

        Assert.Equal(string.Empty, result.Path);
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(status == HttpStatusCode.BadGateway ? null : TimeSpan.FromMinutes(7), result.RetryAfter);
    }

    [Theory]
    [InlineData("KILL/10?_achieved")]
    [InlineData("a\\b_achieved")]
    [InlineData("..\\..\\escape_achieved")]
    [InlineData("WIN:GAME*\"<>|_locked")]
    public async Task KeyWithInvalidFileNameCharacters_IsCachedInsideTheCacheFolder(string key)
    {
        var server = new StubImageServer();
        server.ServeImages(_ => StubImageServer.Image());
        using var cache = CreateStubbedCache(server);

        var result = await cache.GetImagePathAsync(key, new Uri("http://example.com/icon.png"));

        Assert.True(result.Downloaded);
        Assert.Equal(Path.Combine(_baseCacheDir, "english"), Path.GetDirectoryName(Path.GetFullPath(result.Path)));
        Assert.Equal(result.Path, Assert.Single(Directory.GetFiles(Path.Combine(_baseCacheDir, "english"))));
        Assert.Equal(result.Path, cache.TryGetCachedPath(key));
        Assert.Equal(result.Path, cache.TryGetCachedPath(key, "german"));
    }

    [Fact]
    public async Task KeysDifferingOnlyInInvalidCharacters_DoNotShareAFile()
    {
        var server = new StubImageServer();
        server.ServeImages(_ => StubImageServer.Image());
        using var cache = CreateStubbedCache(server);

        var slash = await cache.GetImagePathAsync("a/b", new Uri("http://example.com/1.png"));
        var star = await cache.GetImagePathAsync("a*b", new Uri("http://example.com/2.png"));
        var plain = await cache.GetImagePathAsync("a_b", new Uri("http://example.com/3.png"));

        Assert.Equal(3, new HashSet<string> { slash.Path, star.Path, plain.Path }.Count);
        Assert.Equal("a_b.png", Path.GetFileName(plain.Path));
    }

    [Fact]
    public async Task BrokenDownload_DoesNotDestroyImageStoredMeanwhile()
    {
        var path = Path.Combine(_baseCacheDir, "english", "1.png");
        var server = new StubImageServer();
        server.ServeImages(_ =>
        {
            File.WriteAllBytes(path, StubImageServer.Png); // the other app was faster
            return StubImageServer.Bytes(new byte[] { 1, 2, 3, 4 });
        });
        using var cache = CreateStubbedCache(server);

        var result = await cache.GetImagePathAsync("1", new Uri("http://example.com/1.png"));

        Assert.Equal(string.Empty, result.Path);
        Assert.Equal(StubImageServer.Png, File.ReadAllBytes(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.Combine(_baseCacheDir, "english"))));
    }

    [Fact]
    public async Task ImageBeingWrittenByAnotherProcess_IsUsedInsteadOfFailing()
    {
        var path = Path.Combine(_baseCacheDir, "english", "1.png");
        FileStream? held = null;
        var server = new StubImageServer();
        server.ServeImages(_ =>
        {
            held = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            held.Write(StubImageServer.Png);
            held.Flush();
            return StubImageServer.Image();
        });
        using var cache = CreateStubbedCache(server);

        try
        {
            var result = await cache.GetImagePathAsync("1", new Uri("http://example.com/1.png"), "english", 1);

            Assert.Equal(path, result.Path);
            Assert.False(_tracker.ShouldSkipDownload(1, "english"));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.Combine(_baseCacheDir, "english"))));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [Fact]
    public void LockedCachedImage_StillCountsAsCached()
    {
        var path = Path.Combine(_baseCacheDir, "english", "1.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, StubImageServer.Png);

        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Equal(path, _cache.TryGetCachedPath("1"));
    }

    [Fact]
    public async Task CancelledDownload_DoesNotSlowDownTheDomain()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new StubImageServer
        {
            Images = async (_, token) =>
            {
                requested.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            }
        };
        using var cache = CreateStubbedCache(server, TimeSpan.FromMilliseconds(1));
        using var cts = new CancellationTokenSource();

        var download = cache.GetImagePathAsync("1", new Uri("http://example.com/1.png"), cancellationToken: cts.Token);
        await requested.Task;
        cts.Cancel();
        Assert.Equal(string.Empty, (await download).Path);

        var rateLimiter = typeof(GameImageCache).GetField("_rateLimiter", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
        var failures = (System.Collections.IDictionary)rateLimiter.GetType().GetField("_failureCounts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(rateLimiter)!;
        Assert.Empty(failures);
    }

    private class QueueMessageHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new();

        public QueueMessageHandler(IEnumerable<HttpResponseMessage> responses)
        {
            foreach (var r in responses)
            {
                _responses.Enqueue(r);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_responses.Count > 0)
            {
                return Task.FromResult(_responses.Dequeue());
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
