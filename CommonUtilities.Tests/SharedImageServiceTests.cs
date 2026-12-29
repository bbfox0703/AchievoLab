using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CommonUtilities;
using Xunit;

/// <summary>
/// Drives the whole download path (Store lookup, CDN failover, failure back-off, English fallback)
/// against fake servers and a temporary cache folder.
/// </summary>
public class SharedImageServiceTests : IDisposable
{
    private const string Hash = "24c7c5985e6ad126a4feda8ef93e0b0c5f315c17";
    private const string Cloudflare = "shared.cloudflare.steamstatic.com";
    private const string SteamCdn = "cdn.steamstatic.com";
    private const string Akamai = "shared.akamai.steamstatic.com";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SharedImageServiceTests", Guid.NewGuid().ToString("N"));
    private readonly StubImageServer _server = new();
    private readonly ImageFailureTrackingService _tracker;
    private readonly GameImageCache _cache;
    private readonly StoreApiThrottle _throttle = new(TimeSpan.Zero);
    private readonly SharedImageService _service;

    public SharedImageServiceTests()
    {
        _tracker = new ImageFailureTrackingService(Path.Combine(_dir, "log"));
        var client = new HttpClient(_server);
        _cache = new GameImageCache(Path.Combine(_dir, "ImageCache"), _tracker, maxConcurrentRequestsPerDomain: 4,
            tokenBucketCapacity: 10_000, baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0, httpClient: client);
        _service = new SharedImageService(client, _cache, disposeHttpClient: true, storeApiThrottle: _throttle);
    }

    public void Dispose()
    {
        _service.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best-effort cleanup */ }
    }

    private static string HashedHeader(int appId, string fileName = "header.jpg") =>
        $"https://{Akamai}/store_item_assets/steam/apps/{appId}/{Hash}/{fileName}?t=1";

    private string CachePath(string language, int appId) => Path.Combine(_dir, "ImageCache", language, $"{appId}.png");

    private int FailureCount(int appId, string language)
    {
        if (!File.Exists(_tracker.GetXmlFilePath()))
        {
            return 0;
        }

        return XDocument.Load(_tracker.GetXmlFilePath()).Root!.Elements("Game")
            .Where(game => (int?)game.Attribute("AppId") == appId)
            .Elements("Language")
            .Where(element => (string?)element.Attribute("Code") == language)
            .Select(element => (int?)element.Attribute("FailureCount") ?? 0)
            .SingleOrDefault();
    }

    [Theory]
    [InlineData("english", "header.jpg")]
    [InlineData("tchinese", "header.jpg")]
    [InlineData("tchinese", "header_tchinese.jpg")]
    public async Task StoreHeaderIsUsed_WhenOnlyTheHashedUrlWorks(string language, string fileName)
    {
        _server.Store = (appId, _) => StubImageServer.StoreWithHeader(appId, HashedHeader(appId, fileName));
        _server.ServeImages(uri => uri.AbsolutePath.Contains(Hash) ? StubImageServer.Image() : StubImageServer.Status(HttpStatusCode.NotFound));

        // Many apps, because picking among equally ranked CDNs is random
        for (var appId = 1; appId <= 20; appId++)
        {
            Assert.Equal(CachePath(language, appId), await _service.GetGameImageAsync(appId, language));
            Assert.Equal(0, FailureCount(appId, language));
        }

        // The only URL that works is also asked for first
        Assert.Equal(20, _server.ImageRequests.Count);
    }

    [Fact]
    public async Task StoreHeaderOnUnrankedHost_IsStillTried()
    {
        _server.Store = (appId, _) => StubImageServer.StoreWithHeader(appId, $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header_alt.jpg?t=1");
        _server.ServeImages(uri => uri.Host.Contains("fastly") ? StubImageServer.Image() : StubImageServer.Status(HttpStatusCode.NotFound));

        Assert.Equal(CachePath("tchinese", 7), await _service.GetGameImageAsync(7, "tchinese"));
    }

    [Fact]
    public async Task LocalizedStaticUrl_IsPreferredOverPlainStoreHeader()
    {
        // The Store answers with the English file name when it has no localized art to offer
        _server.Store = (appId, _) => StubImageServer.StoreWithHeader(appId, $"https://{Akamai}/store_item_assets/steam/apps/{appId}/header.jpg?t=1");
        _server.ServeImages(uri => uri.Host == Akamai ? StubImageServer.Image() : StubImageServer.Status(HttpStatusCode.NotFound));

        Assert.Equal(CachePath("tchinese", 7), await _service.GetGameImageAsync(7, "tchinese"));

        Assert.All(_server.ImageRequests, uri => Assert.EndsWith("/header_tchinese.jpg", uri.AbsolutePath));
    }

    [Fact]
    public async Task EveryDistinctUrlIsTriedOnce_BeforeFailureIsRecorded()
    {
        // Same as the predictable Akamai URL apart from the query, so four URLs come down to three
        _server.Store = (appId, _) => StubImageServer.StoreWithHeader(appId, $"https://{Akamai}/store_item_assets/steam/apps/{appId}/header.jpg?t=1");

        await _service.GetGameImageAsync(7, "english");

        Assert.Equal(new[] { SteamCdn, Akamai, Cloudflare }, _server.ImageRequests.Select(uri => uri.Host).Order());
        Assert.Equal(1, FailureCount(7, "english"));

        // Backing off now: another request stays off the network
        _server.ForgetRequests();
        await _service.GetGameImageAsync(7, "english");
        Assert.Empty(_server.StoreRequests);
        Assert.Empty(_server.ImageRequests);
        Assert.Equal(1, FailureCount(7, "english"));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.OK)] // answers, but not with an image
    public async Task NextCdnIsTried_WhenFirstFailsWithoutNotFound(HttpStatusCode cloudflareStatus)
    {
        _server.ServeImages(uri => uri.Host == Cloudflare
            ? cloudflareStatus == HttpStatusCode.OK ? StubImageServer.Bytes(new byte[] { 1, 2, 3, 4 }) : StubImageServer.Status(cloudflareStatus)
            : StubImageServer.Image());

        Assert.Equal(CachePath("english", 7), await _service.GetGameImageAsync(7, "english"));

        Assert.Equal(new[] { Cloudflare, SteamCdn }, _server.ImageRequests.Select(uri => uri.Host));
        Assert.Equal(0, FailureCount(7, "english"));
    }

    [Fact]
    public async Task OneFailedRequest_IsRecordedOnce()
    {
        _server.ServeImages(_ => StubImageServer.Status(HttpStatusCode.InternalServerError));

        await _service.GetGameImageAsync(7, "english");

        Assert.Equal(3, _server.ImageRequests.Count);
        Assert.Equal(1, FailureCount(7, "english"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RefusingCdnIsLeftAlone_ForLaterImages(HttpStatusCode status)
    {
        _server.ServeImages(uri => uri.Host == Cloudflare ? StubImageServer.Status(status) : StubImageServer.Image());

        await _service.GetGameImageAsync(1, "english");
        Assert.True(_service.GetCdnStats()[Cloudflare].IsBlocked);

        _server.ForgetRequests();
        await _service.GetGameImageAsync(2, "english");
        Assert.Equal(SteamCdn, Assert.Single(_server.ImageRequests).Host);
    }

    [Fact]
    public async Task ImageIsNotRecordedAsMissing_WhenItsUrlWasSkippedBecauseOfABlock()
    {
        _server.ServeImages(_ => StubImageServer.Status(HttpStatusCode.TooManyRequests));
        await _service.GetGameImageAsync(1, "english");

        _server.ForgetRequests();
        await _service.GetGameImageAsync(2, "english");

        Assert.Empty(_server.ImageRequests);
        Assert.Equal(0, FailureCount(2, "english"));
    }

    [Fact]
    public async Task EnglishBackOff_IsHonouredByTheFallback()
    {
        _tracker.RecordFailedDownload(7, "english");
        _tracker.RecordFailedDownload(7, "tchinese");

        await _service.GetGameImageAsync(7, "tchinese");

        Assert.Empty(_server.StoreRequests);
        Assert.Empty(_server.ImageRequests);
        Assert.Equal(1, FailureCount(7, "english"));
        Assert.Equal(1, FailureCount(7, "tchinese"));
    }

    [Fact]
    public async Task EnglishFallback_ClearsAnExpiredEnglishFailure()
    {
        _tracker.RecordFailedDownload(7, "english", failedAt: DateTime.UtcNow.AddDays(-1));
        _server.ServeImages(uri => uri.AbsolutePath.EndsWith("/header.jpg") ? StubImageServer.Image() : StubImageServer.Status(HttpStatusCode.NotFound));

        Assert.Equal(CachePath("english", 7), await _service.GetGameImageAsync(7, "tchinese"));

        Assert.Equal(0, FailureCount(7, "english"));
        Assert.Equal(1, FailureCount(7, "tchinese"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task FailedStoreLookup_IsNotRecordedAsMissingImage(HttpStatusCode storeStatus)
    {
        _server.Store = (_, _) => StubImageServer.Status(storeStatus);

        await _service.GetGameImageAsync(7, "tchinese");

        Assert.Equal(6, _server.ImageRequests.Count); // the predictable URLs were still tried
        Assert.False(_tracker.ShouldSkipDownload(7, "tchinese"));
        Assert.False(_tracker.ShouldSkipDownload(7, "english"));
    }

    [Fact]
    public async Task StoreIsNotCalledAgain_AfterItRefusedACall()
    {
        _server.Store = (_, _) => StubImageServer.Status(HttpStatusCode.TooManyRequests);
        _server.ServeImages(uri => uri.Host == Cloudflare ? StubImageServer.Image() : StubImageServer.Status(HttpStatusCode.NotFound));

        for (var appId = 1; appId <= 5; appId++)
        {
            Assert.NotNull(await _service.GetGameImageAsync(appId, "english"));
        }

        Assert.Single(_server.StoreRequests);
        Assert.True(_throttle.IsBlocked);
    }

    [Fact]
    public async Task CancelledDownload_DoesNotCountAgainstTheCdns()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Images = async (_, token) =>
        {
            requested.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };

        var download = _service.GetGameImageAsync(7, "english");
        await requested.Task;
        await _service.SetLanguage("german");
        await download;

        Assert.Single(_server.ImageRequests);
        Assert.All(_service.GetCdnStats().Values, stats => Assert.Equal(1.0, stats.SuccessRate));
        Assert.Equal(0, FailureCount(7, "english"));
    }

    [Fact]
    public async Task ConcurrentRequestsForOneImage_ShareOneDownload()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Images = async (_, _) => { await gate.Task; return StubImageServer.Image(); };

        var requests = new List<Task<string?>>();
        for (var i = 0; i < 20; i++)
        {
            requests.Add(Task.Run(() => _service.GetGameImageAsync(7, "english")));
        }
        gate.SetResult();
        var paths = await Task.WhenAll(requests);

        Assert.All(paths, path => Assert.Equal(CachePath("english", 7), path));
        Assert.Single(_server.StoreRequests);
        Assert.Equal(0, _service.GetPendingRequestsCount());
    }

    [Fact]
    public async Task DownloadThatCannotBeReadBack_IsKept()
    {
        var path = CachePath("english", 7);
        FileStream? held = null;
        _server.ServeImages(_ =>
        {
            // Another process has just written this image and still holds it open
            File.WriteAllBytes(path, StubImageServer.Png);
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            return StubImageServer.Image();
        });

        try
        {
            Assert.Equal(path, await _service.GetGameImageAsync(7, "english"));
        }
        finally
        {
            held?.Dispose();
        }

        Assert.True(File.Exists(path));
        Assert.Equal(0, FailureCount(7, "english"));
    }

    [Fact]
    public async Task PlaceholderIsNotReportedAsAnImageInTheTargetLanguage()
    {
        // The service hands out the placeholder when nothing can be loaded
        Assert.Equal(ImageLoadingHelper.GetNoIconPath(), await _service.GetGameImageAsync(7, "tchinese"));

        var (path, language) = await ImageLoadingHelper.LoadWithEnglishFallbackAsync(_service, 7, "tchinese");

        Assert.Null(path);
        Assert.Equal("", language);
    }

    [Fact]
    public async Task LoadingWithFallback_DoesNotWorkOnTheCallingThread()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath("english", 7))!);
        File.WriteAllBytes(CachePath("english", 7), StubImageServer.Png);

        var callbackThreads = new List<Thread>();
        Task? load = null;
        var caller = new Thread(() => load = ImageLoadingHelper.LoadWithEnglishFallbackAsync(_service, 7, "tchinese",
            onEnglishFallbackLoaded: _ => callbackThreads.Add(Thread.CurrentThread),
            currentLanguageGetter: () =>
            {
                callbackThreads.Add(Thread.CurrentThread);
                return "tchinese";
            }));
        caller.Start();
        caller.Join();
        await load!;

        Assert.Equal(2, callbackThreads.Count);
        Assert.DoesNotContain(caller, callbackThreads);
    }
}
