using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using MyOwnGames.Services;
using Xunit;

namespace MyOwnGames.Tests
{
    public sealed class GameDataServiceTests : IDisposable
    {
        private const string ApiKey = "0123456789abcdef0123456789abcdef";
        private const string AccountA = "76561198000000001";
        private const string AccountB = "76561198000000002";

        private readonly string _dir = Directory.CreateTempSubdirectory("mog-data-").FullName;
        private readonly GameDataService _service;

        private string XmlPath => _service.GetXmlFilePath();

        public GameDataServiceTests() => _service = new GameDataService(_dir);

        public void Dispose() => Directory.Delete(_dir, recursive: true);

        private static SteamGame Game(int appId, string name, string? localized = null) =>
            new() { AppId = appId, NameEn = name, NameLocalized = localized ?? name, IconUrl = "https://example.com/a.jpg" };

        private Task AppendAsync(string account, string language, params SteamGame[] games) =>
            _service.AppendGamesAsync(games, account, ApiKey, language);

        [Fact]
        public async Task Append_MergesLanguagesAndUpdatesGames()
        {
            await AppendAsync(AccountA, "english", Game(10, "One"), Game(20, "Two"));
            await AppendAsync(AccountA, "japanese", Game(10, "One!", "Ichi"), Game(30, "Three", "San"));

            var games = await _service.LoadGamesWithLanguagesAsync();

            Assert.Equal(new[] { 10, 20, 30 }, games.Select(g => g.AppId));
            Assert.Equal("One!", games[0].NameEn);
            Assert.Equal("One", games[0].LocalizedNames["english"]);
            Assert.Equal("Ichi", games[0].LocalizedNames["japanese"]);
            Assert.Equal(3, (await _service.GetExportInfoAsync())!.TotalGames);
        }

        [Fact]
        public async Task ExistingFile_LoadsAndKeepsItsContentWhenUpdated()
        {
            // As written by earlier versions, with a leftover attribute and an old-style name
            File.WriteAllText(XmlPath, $"""
                <?xml version="1.0" encoding="utf-8"?>
                <SteamGames SteamID64="{AccountA}" SteamIdHash="{GameDataService.GetSteamIdHash(AccountA)}" ExportDate="2026-01-24 10:11:12" Language="tchinese" ApiKeyHash="0123****cdef" TotalGames="2" Remaining="5">
                  <Game AppID="10" PlaytimeForever="7">
                    <NameEN>One</NameEN>
                    <Name_tchinese>一</Name_tchinese>
                    <IconURL>u</IconURL>
                  </Game>
                  <Game AppID="20"><NameEN>Two</NameEN><NameLocalized>Old</NameLocalized></Game>
                  <Game AppID="oops"><NameEN>Bad row</NameEN></Game>
                </SteamGames>
                """);

            await AppendAsync(AccountA, "japanese", Game(20, "Two", "Ni"));
            var (games, other) = await _service.LoadForScanAsync(AccountA);

            Assert.False(other);
            Assert.Equal(new[] { 10, 20 }, games.Select(g => g.AppId));
            Assert.Equal(7, games[0].PlaytimeForever);
            Assert.Equal("一", games[0].LocalizedNames["tchinese"]);
            Assert.Equal("Old", games[1].LocalizedNames["legacy"]);
            Assert.Equal("Ni", games[1].LocalizedNames["japanese"]);
        }

        [Fact]
        public async Task Append_InvalidCharactersInNames_AreDropped()
        {
            await AppendAsync(AccountA, "japanese", Game(10, "Bad\u0001Name\uD800", "Joy \U0001F600\u0000!"));

            var game = Assert.Single(await _service.LoadGamesWithLanguagesAsync());

            Assert.Equal("BadName", game.NameEn);
            Assert.Equal("Joy \U0001F600!", game.LocalizedNames["japanese"]);
        }

        [Fact]
        public async Task Append_LeavesOnlyTheFinishedFile()
        {
            await AppendAsync(AccountA, "english", Game(10, "One"));
            await AppendAsync(AccountA, "english", Game(20, "Two"));

            Assert.Equal(new[] { "steam_games.xml" }, Directory.GetFiles(_dir).Select(Path.GetFileName));
        }

        /// <summary>
        /// A save that cannot finish must leave the old list as it was. Holding the file open without
        /// delete sharing makes the final replace fail, while an in-place save would have succeeded.
        /// </summary>
        [Fact]
        public async Task Append_WhenReplacingFails_KeepsTheOldFile()
        {
            await AppendAsync(AccountA, "english", Game(10, "One"));
            var before = File.ReadAllText(XmlPath);

            using (new FileStream(XmlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => AppendAsync(AccountA, "english", Game(20, "Two")));
            }

            Assert.Equal(before, File.ReadAllText(XmlPath));
            Assert.Single(Directory.GetFiles(_dir));
        }

        [Theory]
        [InlineData("")]
        [InlineData("<SteamGames><Game AppID=\"10\"><NameEN>On")]
        public async Task DamagedFile_IsKeptAsideAndDoesNotBlockLaterRuns(string content)
        {
            File.WriteAllText(XmlPath, content);

            Assert.Empty((await _service.LoadForScanAsync(AccountA)).Games);
            await AppendAsync(AccountA, "english", Game(20, "Two"));

            Assert.Equal(20, Assert.Single(await _service.LoadGamesWithLanguagesAsync()).AppId);
            Assert.Equal(content, File.ReadAllText(Assert.Single(Directory.GetFiles(_dir, "steam_games.xml.corrupt-*"))));
        }

        [Fact]
        public async Task UnreadableFile_IsNeitherTreatedAsEmptyNorSetAside()
        {
            await AppendAsync(AccountA, "english", Game(10, "One"));

            using (new FileStream(XmlPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAnyAsync<IOException>(() => _service.LoadForScanAsync(AccountB));
                await Assert.ThrowsAnyAsync<IOException>(() => AppendAsync(AccountA, "english", Game(20, "Two")));
            }

            Assert.Equal(10, Assert.Single(await _service.LoadGamesWithLanguagesAsync()).AppId);
        }

        [Fact]
        public async Task OtherAccount_IsNeverMergedInto()
        {
            await AppendAsync(AccountA, "english", Game(10, "One"));

            var (games, other) = await _service.LoadForScanAsync(AccountB);
            Assert.True(other);
            Assert.Empty(games);
            await Assert.ThrowsAsync<InvalidOperationException>(() => AppendAsync(AccountB, "english", Game(20, "Two")));

            Assert.Equal(10, Assert.Single((await _service.LoadForScanAsync(AccountA)).Games).AppId);
        }

        [Fact]
        public async Task FileWithoutHash_IsCheckedByItsSteamId()
        {
            File.WriteAllText(XmlPath, $"<SteamGames SteamID64=\"{AccountA}\"><Game AppID=\"10\"/></SteamGames>");

            Assert.True((await _service.LoadForScanAsync(AccountB)).BelongsToOtherAccount);
            Assert.Single((await _service.LoadForScanAsync(AccountA)).Games);
        }

        /// <summary>Switching back and forth quickly gives the backups the same timestamp.</summary>
        [Fact]
        public async Task Archive_NeverReplacesAnEarlierBackup()
        {
            for (int i = 1; i <= 3; i++)
            {
                await AppendAsync(i % 2 == 1 ? AccountA : AccountB, "english", Game(i, $"Game {i}"));
                Assert.Null(await _service.ArchiveOtherAccountAsync(i % 2 == 1 ? AccountA : AccountB));
                Assert.NotNull(await _service.ArchiveOtherAccountAsync(i % 2 == 1 ? AccountB : AccountA));
                Assert.False(File.Exists(XmlPath));
            }

            var saved = Directory.GetFiles(_dir, "steam_games.xml.backup-*")
                .Select(path => (string)XDocument.Load(path).Root!.Element("Game")!.Attribute("AppID")!)
                .Order();
            Assert.Equal(new[] { "1", "2", "3" }, saved);
        }

        [Fact]
        public async Task ExportDate_DoesNotDependOnTheRegionalFormat()
        {
            var prior = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("th-TH"); // Buddhist calendar
                await AppendAsync(AccountA, "english", Game(10, "One"));
                var written = XDocument.Load(XmlPath).Root!.Attribute("ExportDate")!.Value;
                Assert.StartsWith(DateTime.Now.Year.ToString(CultureInfo.InvariantCulture), written);

                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                var info = await _service.GetExportInfoAsync();
                Assert.Equal(DateTime.Now.Year, info!.ExportDate!.Value.Year);
            }
            finally
            {
                CultureInfo.CurrentCulture = prior;
            }
        }

        [Fact]
        public async Task ExportInfo_SurvivesBadAttributes()
        {
            File.WriteAllText(XmlPath, "<SteamGames SteamIdHash=\"abc\" ExportDate=\"24.01.0115\" TotalGames=\"many\" Language=\"japanese\"/>");

            var info = await _service.GetExportInfoAsync();

            Assert.Equal("abc", info!.SteamIdHash);
            Assert.Equal("japanese", info.Language);
            Assert.Null(info.ExportDate);
            Assert.Equal(0, info.TotalGames);
        }

        [Fact]
        public async Task StubFile_ShowsThePrompt()
        {
            File.WriteAllText(XmlPath, "<SteamGames />"); // earlier versions left this on a fresh install

            var games = await _service.LoadGamesWithLanguagesAsync();
            var status = GameExportInfo.DescribeSavedGames(games.Count, await _service.GetExportInfoAsync());

            Assert.StartsWith("Ready.", status);
        }

        [Fact]
        public void DescribeSavedGames_ShowsTheDateOnlyWhenKnown()
        {
            var info = new GameExportInfo { ExportDate = new DateTime(2026, 1, 24), Language = "japanese" };

            Assert.Equal("Loaded 3 saved games (exported: 2026-01-24, language: japanese)", GameExportInfo.DescribeSavedGames(3, info));
            Assert.Equal("Loaded 3 saved games", GameExportInfo.DescribeSavedGames(3, new GameExportInfo()));
        }

        [Theory]
        [InlineData(ApiKey, "0123****cdef")]
        [InlineData("short", "****")]
        public async Task ApiKey_IsNeverWrittenInFull(string key, string expected)
        {
            await _service.AppendGamesAsync(new[] { Game(10, "One") }, AccountA, key);

            var xml = File.ReadAllText(XmlPath);
            Assert.DoesNotContain(key, xml);
            Assert.Equal(expected, (string?)XDocument.Parse(xml).Root!.Attribute("ApiKeyHash"));
        }

        [Fact]
        public void SteamIdHash_StaysTheSameBetweenVersions() =>
            // Saved files are recognised by it
            Assert.Equal("17e6c523d23b7d908e9daef4d2d8cf307740ba396581627072be951a862b26f1", GameDataService.GetSteamIdHash(AccountA));
    }
}
