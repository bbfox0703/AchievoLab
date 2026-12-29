using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MyOwnGames;
using MyOwnGames.Services;
using Xunit;

// Every class that makes calls through SteamApiService belongs to this collection: its 429 block is
// process-wide, so classes running side by side could trip or clear it for each other.
[Collection("SteamApiRateLimitBlock")]
public class SteamApiServiceRateLimiterTests
{
    private const string ApiKey = "0123456789abcdef0123456789abcdef";
    private const string SteamId = "76561198000000000";

    private readonly JumpingClock _clock = new();

    public SteamApiServiceRateLimiterTests()
    {
        // The 429 block is process-wide, so another test tripping it would block these.
        SteamApiService.ResetRateLimitBlock();
    }

    [Fact]
    public async Task GetOwnedGamesAsync_RespectsSteamThrottle()
    {
        using var rateLimiter = new RateLimiterService(new RateLimiterOptions(), _clock);
        await rateLimiter.WaitSteamAsync(); // establishes the last call time

        using var httpClient = new HttpClient(new FakeSteamHandler());
        var service = new SteamApiService(ApiKey, httpClient, false, rateLimiter, rateLimiter);

        await service.GetOwnedGamesAsync(SteamId, targetLanguage: "english");

        Assert.InRange(Assert.Single(_clock.Waits), TimeSpan.FromSeconds(5.5), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task GetLocalizedGameNameAsync_RespectsSteamThrottle()
    {
        using var rateLimiter = new RateLimiterService(new RateLimiterOptions(), _clock);
        using var httpClient = new HttpClient(new FakeSteamHandler());
        var service = new SteamApiService(ApiKey, httpClient, false, rateLimiter, rateLimiter);

        var method = typeof(SteamApiService).GetMethod("GetLocalizedGameNameAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        // initial call to establish last call time
        var first = (Task<string>)method!.Invoke(service, new object[] { 10, "Test", "german", CancellationToken.None })!;
        await first;
        Assert.Empty(_clock.Waits);

        var second = (Task<string>)method.Invoke(service, new object[] { 10, "Test", "german", CancellationToken.None })!;
        await second;

        Assert.InRange(Assert.Single(_clock.Waits), TimeSpan.FromSeconds(5.5), TimeSpan.FromSeconds(8));
    }

    private class FakeSteamHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.Contains("GetOwnedGames"))
            {
                var json = "{\"response\":{\"game_count\":1,\"games\":[{\"appid\":10,\"name\":\"Test\",\"playtime_forever\":0}]}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            if (uri.Contains("appdetails"))
            {
                var json = "{\"10\":{\"success\":true,\"data\":{\"name\":\"Test Local\"}}}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
