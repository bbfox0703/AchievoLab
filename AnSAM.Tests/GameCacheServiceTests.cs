using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using AnSAM.Services;
using AnSAM.Steam;
using CommonUtilities;
using Xunit;

// GameListService holds the parsed list in a static property, so its users must not run in parallel.
[Collection(nameof(GameListService))]
public class GameCacheServiceTests
{
    private sealed class StubSteamClient : ISteamClient
    {
        public bool Initialized => true;
        public bool IsSubscribedApp(uint appId) => appId == 2;
        public string? GetAppData(uint appId, string key) => appId == 2 && key == "name" ? "Two" : null;
    }

    private sealed class ExtraSteamClient : ISteamClient
    {
        public bool Initialized => true;
        public bool IsSubscribedApp(uint appId) => appId == 570;
        public string? GetAppData(uint appId, string key) => appId == 570 && key == "name" ? "Dota 2" : null;
    }

    // Steam at its sign-in prompt: the client connects but every ownership query returns false.
    private sealed class SignedOutSteamClient : ISteamClient
    {
        public bool Initialized => true;
        public bool IsSubscribedApp(uint appId) => false;
        public string? GetAppData(uint appId, string key) => null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string xml = "<games><game>1</game><game>2</game></games>";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task RefreshUpdatesUserGamesCache()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);
            var userGamesPath = Path.Combine(cacheDir, "usergames.xml");
            File.WriteAllText(userGamesPath, "<games><game id=\"1\" /></games>");

            var steam = new StubSteamClient();
            using var http = new HttpClient(new StubHandler());

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);
            Assert.Collection(apps, a => Assert.Equal(2, a.AppId));

            var doc = XDocument.Load(userGamesPath);
            var ids = doc.Root?.Elements("game").Select(g => (int?)g.Attribute("id")).Where(i => i.HasValue).Select(i => i!.Value).ToArray();
            Assert.Equal(new[] { 2 }, ids);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task SteamGamesXmlIdsAreProcessedCorrectly()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);

            var steamGamesPath = Path.Combine(cacheDir, "steam_games.xml");
            File.WriteAllText(steamGamesPath, "<SteamGames><Game><AppID>570</AppID></Game></SteamGames>");

            var steam = new ExtraSteamClient();
            using var http = new HttpClient(new StubHandler());

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);
            Assert.Contains(apps, a => a.AppId == 570);

            var userGamesPath = Path.Combine(cacheDir, "usergames.xml");
            var doc = XDocument.Load(userGamesPath);
            var ids = doc.Root?.Elements("game").Select(g => (int?)g.Attribute("id")).Where(i => i.HasValue).Select(i => i!.Value).ToArray();
            Assert.NotNull(ids);
            Assert.Contains(570, ids!);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task UnionStrategyMergesAllSources()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);

            // Setup three sources with different App IDs
            // games.xml contributes: 1, 2
            // usergames.xml contributes: 2, 3 (2 is duplicate)
            // steam_games.xml contributes: 3, 4 (3 is duplicate)

            var userGamesPath = Path.Combine(cacheDir, "usergames.xml");
            File.WriteAllText(userGamesPath, "<games><game id=\"2\" /><game id=\"3\" /></games>");

            var steamGamesPath = Path.Combine(cacheDir, "steam_games.xml");
            File.WriteAllText(steamGamesPath, "<SteamGames><Game><AppID>3</AppID></Game><Game><AppID>4</AppID></Game></SteamGames>");

            var steam = new StubSteamClient(); // Only owns App ID 2
            using var http = new HttpClient(new StubHandler()); // Returns App IDs 1, 2

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);

            // Should only return App ID 2 (the only one owned according to StubSteamClient)
            Assert.Collection(apps, a => Assert.Equal(2, a.AppId));

            // But usergames.xml should be updated with only owned games
            var doc = XDocument.Load(userGamesPath);
            var ids = doc.Root?.Elements("game").Select(g => (int?)g.Attribute("id")).Where(i => i.HasValue).Select(i => i!.Value).ToArray();
            Assert.Equal(new[] { 2 }, ids);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task SteamSignedOutFallsBackToCachedGamesAndKeepsUserGames()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);

            var userGamesPath = Path.Combine(cacheDir, "usergames.xml");
            const string userGamesXml = "<games><game id=\"3\" /><game id=\"400\" /></games>";
            File.WriteAllText(userGamesPath, userGamesXml);

            File.WriteAllText(Path.Combine(cacheDir, "steam_games.xml"),
                "<SteamGames><Game AppID=\"400\"><NameEN>Portal</NameEN></Game></SteamGames>");

            var steam = new SignedOutSteamClient();
            using var http = new HttpClient(new StubHandler()); // Returns App IDs 1, 2

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);

            // Only the user's own games, not the global catalog from games.xml
            Assert.Equal(new[] { 3, 400 }, apps.Select(a => a.AppId).OrderBy(i => i));
            Assert.All(apps, a => Assert.False(a.OwnershipVerified));
            Assert.Equal("Portal", apps.Single(a => a.AppId == 400).Title);
            Assert.Equal("3", apps.Single(a => a.AppId == 3).Title);

            // The empty answer must not overwrite the last known owned list
            Assert.Equal(userGamesXml, File.ReadAllText(userGamesPath));
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task SteamSignedOutWithoutCacheReturnsEmpty()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var steam = new SignedOutSteamClient();
            using var http = new HttpClient(new StubHandler()); // Returns App IDs 1, 2

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);

            Assert.Empty(apps);
            Assert.False(File.Exists(Path.Combine(baseDir, "cache", "usergames.xml")));
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task SteamNotRunningFallsBackToCachedGames()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(cacheDir, "steam_games.xml"),
                "<SteamGames><Game AppID=\"400\"><NameEN>Portal</NameEN></Game></SteamGames>");

            var steam = new UninitializedSteamClient();
            using var http = new HttpClient(new StubHandler());

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);

            var app = Assert.Single(apps);
            Assert.Equal("Portal", app.Title);
            Assert.False(app.OwnershipVerified);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public void DescribeSteamProblemSeparatesNotRunningFromNotSignedIn()
    {
        var verified = new[] { new AnSAM.SteamAppData(1, "One") };
        var cached = new[] { new AnSAM.SteamAppData(1, "One", OwnershipVerified: false) };
        var none = Array.Empty<AnSAM.SteamAppData>();

        Assert.Null(GameCacheService.DescribeSteamProblem(true, verified));

        Assert.Contains("not signed in", GameCacheService.DescribeSteamProblem(true, cached));
        Assert.Contains("1 cached games", GameCacheService.DescribeSteamProblem(true, cached));
        Assert.Contains("not signed in", GameCacheService.DescribeSteamProblem(true, none));
        Assert.Contains("No cached games", GameCacheService.DescribeSteamProblem(true, none));

        Assert.Contains("not running", GameCacheService.DescribeSteamProblem(false, cached));
        Assert.Contains("not running", GameCacheService.DescribeSteamProblem(false, none));
    }

    [Fact]
    public async Task OwnedGamesAreMarkedVerified()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var steam = new StubSteamClient(); // Owns App ID 2
            using var http = new HttpClient(new StubHandler());

            var apps = await GameCacheService.RefreshAsync(baseDir, steam, http);

            Assert.All(apps, a => Assert.True(a.OwnershipVerified));
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public void TryAddUserGameAddsNewAppIdWhenOwned()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var steam = new StubSteamClient(); // Owns App ID 2

            // Add App ID 2 (owned)
            var added = GameCacheService.TryAddUserGame(baseDir, steam, 2);
            Assert.Equal(AddUserGameResult.Saved, added);

            // Verify it was written to usergames.xml
            var userGamesPath = Path.Combine(baseDir, "cache", "usergames.xml");
            Assert.True(File.Exists(userGamesPath));

            var doc = XDocument.Load(userGamesPath);
            var ids = doc.Root?.Elements("game").Select(g => (int?)g.Attribute("id")).Where(i => i.HasValue).Select(i => i!.Value).ToArray();
            Assert.Equal(new[] { 2 }, ids);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public void TryAddUserGameReturnsNotOwnedWhenNotOwned()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var steam = new StubSteamClient(); // Only owns App ID 2

            // Try to add App ID 999 (not owned)
            var added = GameCacheService.TryAddUserGame(baseDir, steam, 999);
            Assert.Equal(AddUserGameResult.NotOwned, added);

            // Verify usergames.xml was not created
            var userGamesPath = Path.Combine(baseDir, "cache", "usergames.xml");
            Assert.False(File.Exists(userGamesPath));
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public void TryAddUserGamePreservesExistingIds()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var cacheDir = Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);
            var userGamesPath = Path.Combine(cacheDir, "usergames.xml");

            // Pre-populate with App ID 2
            File.WriteAllText(userGamesPath, "<games><game id=\"2\" /></games>");

            var steam = new StubSteamClient(); // Owns App ID 2

            // Add App ID 2 again (should be idempotent)
            var added = GameCacheService.TryAddUserGame(baseDir, steam, 2);
            Assert.Equal(AddUserGameResult.Saved, added);

            // Verify no duplicates
            var doc = XDocument.Load(userGamesPath);
            var ids = doc.Root?.Elements("game").Select(g => (int?)g.Attribute("id")).Where(i => i.HasValue).Select(i => i!.Value).ToArray();
            Assert.Equal(new[] { 2 }, ids);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public void TryAddUserGameReturnsNotOwnedWhenSteamNotInitialized()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var steam = new UninitializedSteamClient();

            var added = GameCacheService.TryAddUserGame(baseDir, steam, 2);
            Assert.Equal(AddUserGameResult.NotOwned, added);
        }
        finally
        {
            try { Directory.Delete(baseDir, true); }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }
    }

    [Fact]
    public async Task RefreshUsesOtherSourcesWhenGameListIsNotXml()
    {
        var baseDir = CreateBaseDir("<games><game id=\"2\" /></games>");
        try
        {
            using var http = new HttpClient(new HtmlHandler());

            var apps = await GameCacheService.RefreshAsync(baseDir, new StubSteamClient(), http);

            Assert.Equal(2, Assert.Single(apps).AppId);
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public async Task RefreshKeepsGameAddedDuringOwnershipScan()
    {
        var baseDir = CreateBaseDir("<games><game id=\"1\" /></games>");
        try
        {
            // "Launch by App ID" adds 999, which no source lists, while the scan is running
            var steam = new CallbackSteamClient(ownedId: 2, onFirstQuery: () =>
                Assert.Equal(AddUserGameResult.Saved,
                    GameCacheService.TryAddUserGame(baseDir, new CallbackSteamClient(ownedId: 999), 999)));
            using var http = new HttpClient(new StubHandler()); // Returns App IDs 1, 2

            await GameCacheService.RefreshAsync(baseDir, steam, http);

            // 1 was scanned and is not owned, so it is still dropped
            Assert.Equal(new[] { 2, 999 }, ReadUserGameIds(baseDir));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public async Task RefreshDoesNotSavePartialListWhenSteamClientCloses()
    {
        var baseDir = CreateBaseDir("<games><game id=\"1\" /><game id=\"2\" /><game id=\"3\" /></games>");
        try
        {
            // Owns everything, but is disposed after the first answer
            var steam = new ClosingSteamClient();
            using var http = new HttpClient(new StubHandler());

            await GameCacheService.RefreshAsync(baseDir, steam, http);

            Assert.Equal(1, steam.Queries);
            Assert.Equal(new[] { 1, 2, 3 }, ReadUserGameIds(baseDir));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void TryAddUserGameLeavesUnreadableFileAlone()
    {
        const string userGamesXml = "<games><game id=\"1\" /></games>";
        var baseDir = CreateBaseDir(userGamesXml);
        try
        {
            // Unreadable but replaceable, like a file another program locks only for a moment
            var file = new FileInfo(UserGamesPath(baseDir));
            var denyRead = new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
            var security = file.GetAccessControl();
            security.AddAccessRule(denyRead);
            file.SetAccessControl(security);

            Assert.Equal(AddUserGameResult.OwnedButNotSaved,
                GameCacheService.TryAddUserGame(baseDir, new StubSteamClient(), 2));

            security.RemoveAccessRule(denyRead);
            file.SetAccessControl(security);
            Assert.Equal(userGamesXml, File.ReadAllText(UserGamesPath(baseDir)));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void TryAddUserGameRecreatesCorruptFile()
    {
        var baseDir = CreateBaseDir("<games><game id=");
        try
        {
            Assert.Equal(AddUserGameResult.Saved,
                GameCacheService.TryAddUserGame(baseDir, new StubSteamClient(), 2));

            Assert.Equal(new[] { 2 }, ReadUserGameIds(baseDir));
            Assert.Equal(new[] { "usergames.xml" },
                Directory.GetFiles(Path.Combine(baseDir, "cache")).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(baseDir, true);
        }
    }

    private static string UserGamesPath(string baseDir) => Path.Combine(baseDir, "cache", "usergames.xml");

    private static string CreateBaseDir(string userGamesXml)
    {
        var baseDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(baseDir, "cache"));
        File.WriteAllText(UserGamesPath(baseDir), userGamesXml);
        return baseDir;
    }

    private static int[] ReadUserGameIds(string baseDir) =>
        XDocument.Load(UserGamesPath(baseDir)).Root!.Elements("game").Select(g => (int)g.Attribute("id")!).ToArray();

    private sealed class HtmlHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<!DOCTYPE html><html><body>Sign in to the network</body></html>", Encoding.UTF8, "text/html")
            });
    }

    private sealed class CallbackSteamClient(int ownedId, Action? onFirstQuery = null) : ISteamClient
    {
        private Action? _onFirstQuery = onFirstQuery;

        public bool Initialized => true;
        public string? GetAppData(uint appId, string key) => null;

        public bool IsSubscribedApp(uint appId)
        {
            var callback = _onFirstQuery;
            _onFirstQuery = null;
            callback?.Invoke();
            return appId == ownedId;
        }
    }

    // Behaves like SteamClient when the window closes during the scan.
    private sealed class ClosingSteamClient : ISteamClient
    {
        public int Queries { get; private set; }
        public bool Initialized => Queries == 0;
        public string? GetAppData(uint appId, string key) => null;

        public bool IsSubscribedApp(uint appId)
        {
            Queries++;
            return true;
        }
    }

    private sealed class UninitializedSteamClient : ISteamClient
    {
        public bool Initialized => false;
        public bool IsSubscribedApp(uint appId) => false;
        public string? GetAppData(uint appId, string key) => null;
    }
}
