using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;
using Xunit;

public class GameImageServiceTests : IDisposable
{
    private const int AppId = 12345;
    private static readonly byte[] PngBytes = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly ImageFailureTrackingService _tracker;
    private readonly FakeSteamHandler _steam = new();
    private readonly SharedImageService _service;

    public GameImageServiceTests()
    {
        _tracker = new ImageFailureTrackingService(Path.Combine(_tempDir, "log"));
        var client = new HttpClient(_steam);
        var cache = new GameImageCache(Path.Combine(_tempDir, "ImageCache"), _tracker, baseDomainDelay: TimeSpan.Zero, jitterSeconds: 0, httpClient: client);
        _service = new SharedImageService(client, cache, disposeHttpClient: true, storeApiThrottle: new StoreApiThrottle(TimeSpan.Zero));
    }

    public void Dispose()
    {
        _service.Dispose();
        try { Directory.Delete(_tempDir, true); }
        catch
        {
            // Ignore cleanup failures in test teardown
        }
    }

    [Fact]
    public async Task InvalidCachedImage_RemovedAndFailureRecorded()
    {
        var oldTime = DateTime.UtcNow.AddDays(-1);
        _tracker.RecordFailedDownload(AppId, "english", failedAt: oldTime);

        var cacheField = typeof(SharedImageService).GetField("_imageCache", BindingFlags.NonPublic | BindingFlags.Instance);
        var memoryCache = (ConcurrentDictionary<string, string>)cacheField!.GetValue(_service)!;
        var cacheKey = $"{AppId}_english";
        var invalidPath = Path.Combine(_tempDir, "invalid.bin");
        File.WriteAllText(invalidPath, "not an image");
        memoryCache[cacheKey] = invalidPath;

        await _service.GetGameImageAsync(AppId, "english"); // the replacement cannot be downloaded either

        Assert.False(File.Exists(invalidPath));
        Assert.False(memoryCache.ContainsKey(cacheKey));

        var record = Assert.Single(_tracker.GetFailedRecords());
        Assert.Equal((AppId, "english"), (record.AppId, record.Language));
        Assert.True(record.LastFailed > oldTime.AddHours(1));
    }

    [Fact]
    public async Task ImageDownloadCompleted_FiresAgain_AfterLanguageChange()
    {
        _steam.ImagesAvailable = true;
        var paths = new List<string?>();
        _service.ImageDownloadCompleted += (_, path) => paths.Add(path);

        await _service.GetGameImageAsync(AppId); // initial download in english
        await _service.GetGameImageAsync(AppId); // already announced
        await _service.SetLanguage("german");
        await _service.GetGameImageAsync(AppId); // download after language switch
        await _service.SetLanguage("english");
        await _service.GetGameImageAsync(AppId); // cached, but announced again for the new language

        Assert.Equal(new[] { "english", "german", "english" }, paths.Select(path => Path.GetFileName(Path.GetDirectoryName(path))));
    }

    private sealed class FakeSteamHandler : HttpMessageHandler
    {
        public bool ImagesAvailable { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "store.steampowered.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"{AppId}\":{{\"success\":false}}}}")
                });
            }

            return Task.FromResult(ImagesAvailable
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(PngBytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
