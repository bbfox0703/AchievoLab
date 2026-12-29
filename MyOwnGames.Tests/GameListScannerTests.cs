using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;
using MyOwnGames.Services;
using Xunit;

namespace MyOwnGames.Tests
{
    [Collection("SteamApiRateLimitBlock")]
    public sealed class GameListScannerTests : IDisposable
    {
        private const string ApiKey = "0123456789abcdef0123456789abcdef";
        private const string AccountA = "76561198000000001";
        private const string AccountB = "76561198000000002";

        private readonly string _dir = Directory.CreateTempSubdirectory("mog-scan-").FullName;
        private readonly GameDataService _data;
        private readonly RateLimiterService _limiter = new(
            new RateLimiterOptions { SteamMaxCallsPerMinute = 1000 }, new JumpingClock());
        private readonly MockSteamHttpHandler _steam = new();
        private readonly List<int> _shown = new();
        private string? _backupPath;

        public GameListScannerTests()
        {
            SteamApiService.ResetRateLimitBlock();
            _data = new GameDataService(_dir);
        }

        public void Dispose()
        {
            _limiter.Dispose();
            Directory.Delete(_dir, recursive: true);
        }

        private static OwnedGame[] Owned(params int[] appIds) =>
            appIds.Select(id => new OwnedGame { appid = id, name = $"Game {id}" }).ToArray();

        private async Task<GameScanResult> ScanAsync(string account, string language,
            Action<SteamGame>? onGame = null, CancellationToken cancellationToken = default)
        {
            using var httpClient = new HttpClient(_steam);
            using var steam = new SteamApiService(ApiKey, httpClient, false, _limiter, _limiter,
                new StoreApiThrottle(TimeSpan.Zero, new JumpingClock()));

            var scanner = new GameListScanner(_data, steam)
            {
                GameRetrieved = game =>
                {
                    _shown.Add(game.AppId);
                    onGame?.Invoke(game);
                    return Task.CompletedTask;
                },
                OtherAccountArchived = path =>
                {
                    _backupPath = path;
                    return Task.CompletedTask;
                }
            };
            return await scanner.RunAsync(account, ApiKey, language, cancellationToken);
        }

        private async Task SaveListOfAccountAAsync()
        {
            await _data.AppendGamesAsync(
                new[] { new SteamGame { AppId = 1, NameEn = "Mine", NameLocalized = "Meins" } }, AccountA, ApiKey, "german");
        }

        private async Task<Dictionary<int, string?>> SavedNamesAsync(string language) =>
            (await _data.LoadGamesWithLanguagesAsync())
                .ToDictionary(g => g.AppId, g => g.LocalizedNames.GetValueOrDefault(language));

        [Fact]
        public async Task LocalizedScan_SavesEnglishAndLocalizedNames()
        {
            _steam.WithOwnedGamesResponse(AccountA, Owned(1, 2))
                .WithAppDetailsResponse(1, "german", "Spiel 1")
                .WithAppDetailsNotFound(2);

            var result = await ScanAsync(AccountA, "german");

            Assert.Equal(2, result.Total);
            Assert.Equal(new[] { 1, 2 }, _shown);
            var german = await SavedNamesAsync("german");
            Assert.Equal("Spiel 1", german[1]);
            Assert.Null(german[2]); // not found, so the next scan asks again
            Assert.Equal("Game 2", (await SavedNamesAsync("english"))[2]);
        }

        [Fact]
        public async Task NamedGames_AreNotLookedUpAgain()
        {
            await SaveListOfAccountAAsync();
            _steam.WithOwnedGamesResponse(AccountA, Owned(1, 2)).WithAppDetailsResponse(2, "german", "Spiel 2");

            var result = await ScanAsync(AccountA, "german");

            Assert.Equal(new[] { 2 }, _shown);
            Assert.Equal(1, Assert.Single(result.AlreadyNamed).AppId);
            Assert.Equal("Meins", (await SavedNamesAsync("german"))[1]);
        }

        [Fact]
        public async Task CancelledScan_KeepsTheNamesFetchedSoFar()
        {
            using var cts = new CancellationTokenSource();
            _steam.WithOwnedGamesResponse(AccountA, Owned(1, 2, 3))
                .WithAppDetailsResponse(1, "german", "Spiel 1")
                .WithAppDetailsResponse(2, "german", "Spiel 2")
                .WithAppDetailsResponse(3, "german", "Spiel 3");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScanAsync(AccountA, "german",
                game => { if (game.AppId == 2) cts.Cancel(); }, cts.Token));

            var german = await SavedNamesAsync("german");
            Assert.Equal("Spiel 1", german[1]);
            Assert.Equal("Spiel 2", german[2]);
            Assert.Null(german[3]);
        }

        [Fact]
        public async Task ShowingAGameFails_ItsNameIsStillSaved()
        {
            _steam.WithOwnedGamesResponse(AccountA, Owned(1)).WithAppDetailsResponse(1, "german", "Spiel 1");

            // This is how showing a game ends while the window is closing
            await Assert.ThrowsAnyAsync<Exception>(() => ScanAsync(AccountA, "german",
                _ => throw new OperationCanceledException()));

            Assert.Equal("Spiel 1", (await SavedNamesAsync("german"))[1]);
        }

        [Fact]
        public async Task RateLimitedScan_KeepsTheNamesFetchedSoFar()
        {
            _steam.WithOwnedGamesResponse(AccountA, Owned(1, 2, 3))
                .WithAppDetailsResponse(1, "german", "Spiel 1")
                .WithAppDetailsStatus(2, HttpStatusCode.TooManyRequests);

            var ex = await Assert.ThrowsAsync<Exception>(() => ScanAsync(AccountA, "german"));

            Assert.Contains("refusing requests", ex.Message);
            Assert.Equal("Spiel 1", (await SavedNamesAsync("german"))[1]);
        }

        [Fact]
        public async Task LocalizedNames_AreSavedWhileTheScanRuns()
        {
            var ids = Enumerable.Range(1, 15).ToArray();
            _steam.WithOwnedGamesResponse(AccountA, Owned(ids));
            foreach (var id in ids)
                _steam.WithAppDetailsResponse(id, "german", $"Spiel {id}");

            int savedWhenLastGameArrived = 0;
            await ScanAsync(AccountA, "german", game =>
            {
                if (game.AppId == 15)
                    savedWhenLastGameArrived = File.ReadAllText(_data.GetXmlFilePath()).Split("<Name_german>").Length - 1;
            });

            Assert.Equal(10, savedWhenLastGameArrived);
            Assert.All((await SavedNamesAsync("german")).Values, Assert.NotNull);
        }

        [Theory]
        [InlineData("english")]
        [InlineData("german")]
        public async Task WrongSteamId_WithoutGames_ChangesNothing(string language)
        {
            await SaveListOfAccountAAsync();
            var before = File.ReadAllText(_data.GetXmlFilePath());
            _steam.WithOwnedGamesResponse(AccountB, null);

            var result = await ScanAsync(AccountB, language);

            Assert.Equal(0, result.Total);
            Assert.Null(_backupPath);
            Assert.Equal(before, File.ReadAllText(_data.GetXmlFilePath()));
        }

        [Fact]
        public async Task WrongSteamId_RequestFails_ChangesNothing()
        {
            await SaveListOfAccountAAsync();
            var before = File.ReadAllText(_data.GetXmlFilePath());
            _steam.WithHttpError(HttpStatusCode.InternalServerError);

            await Assert.ThrowsAsync<Exception>(() => ScanAsync(AccountB, "german"));

            Assert.Null(_backupPath);
            Assert.Equal(before, File.ReadAllText(_data.GetXmlFilePath()));
        }

        [Theory]
        [InlineData("english")]
        [InlineData("german")]
        public async Task OtherAccount_StartsANewListAndKeepsTheOldOne(string language)
        {
            await SaveListOfAccountAAsync();
            var before = File.ReadAllText(_data.GetXmlFilePath());
            // Both accounts own game 1, whose saved name must not count for the new list
            _steam.WithOwnedGamesResponse(AccountB, Owned(1, 2))
                .WithAppDetailsResponse(1, "german", "Spiel 1")
                .WithAppDetailsResponse(2, "german", "Spiel 2");

            var result = await ScanAsync(AccountB, language);

            Assert.Empty(result.AlreadyNamed);
            Assert.Equal(new[] { 1, 2 }, _shown);
            Assert.NotNull(_backupPath);
            Assert.Equal(before, File.ReadAllText(_backupPath!));
            var saved = await SavedNamesAsync(language);
            Assert.Equal(language == "english" ? "Game 1" : "Spiel 1", saved[1]);
            Assert.Equal(2, saved.Count);
        }

        [Fact]
        public async Task OldListCannotBeSetAside_StopsInsteadOfMixingAccounts()
        {
            await SaveListOfAccountAAsync();
            var path = _data.GetXmlFilePath();
            var before = File.ReadAllText(path);
            _steam.WithOwnedGamesResponse(AccountB, Owned(2));

            // Shares reading but not renaming
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await Assert.ThrowsAsync<Exception>(() => ScanAsync(AccountB, "english"));
            }

            Assert.Empty(_shown);
            Assert.Equal(before, File.ReadAllText(path));
        }
    }
}
