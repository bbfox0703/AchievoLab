using System;
using System.IO;
using System.Threading.Tasks;
using AnSAM.Services;
using CommonUtilities;
using Xunit;

namespace AnSAM.Tests
{
    public class LocalizedTitleLoaderTests : IDisposable
    {
        private const string Xml =
            "<SteamGames>" +
            "<Game AppID=\"400\"><NameEN>Portal</NameEN><Name_tchinese>傳送門</Name_tchinese><Name_japanese>ポータル</Name_japanese><Name_french /></Game>" +
            "<Game AppID=\"620\"><NameEN>Portal 2</NameEN></Game>" +
            "<Game><Name_tchinese>x</Name_tchinese></Game>" +
            "</SteamGames>";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"LocalizedTitleLoaderTests_{Guid.NewGuid()}");
        private string XmlPath => Path.Combine(_dir, "steam_games.xml");

        public LocalizedTitleLoaderTests() => Directory.CreateDirectory(_dir);

        public void Dispose() => Directory.Delete(_dir, true);

        [Fact]
        public async Task ReadsTitlesByLanguage()
        {
            File.WriteAllText(XmlPath, Xml);

            var titles = await LocalizedTitleLoader.LoadAsync(XmlPath);

            var game = Assert.Single(titles!);
            Assert.Equal(400, game.Key);
            Assert.Equal(2, game.Value.Count);
            Assert.Equal("傳送門", game.Value["tchinese"]);
            Assert.Equal("ポータル", game.Value["japanese"]);
        }

        [Fact]
        public async Task ReturnsNullWhenTheFileCannotBeRead()
        {
            Assert.Null(await LocalizedTitleLoader.LoadAsync(XmlPath));

            File.WriteAllText(XmlPath, "<SteamGames><Game");
            Assert.Null(await LocalizedTitleLoader.LoadAsync(XmlPath));

            File.WriteAllText(XmlPath, Xml);
            using var otherProcess = new CrossProcessFileLock(XmlPath);
            Assert.True(otherProcess.TryAcquire(TimeSpan.Zero));
            Assert.Null(await LocalizedTitleLoader.LoadAsync(XmlPath, TimeSpan.Zero));
        }

        [Fact]
        public async Task WaitingForTheLock_DoesNotBlockTheCaller()
        {
            File.WriteAllText(XmlPath, Xml);
            using var otherProcess = new CrossProcessFileLock(XmlPath);
            Assert.True(otherProcess.TryAcquire(TimeSpan.Zero));

            var load = LocalizedTitleLoader.LoadAsync(XmlPath, TimeSpan.FromMinutes(1));

            // A blocking wait would only get here after giving up, with a null result
            otherProcess.Release();
            Assert.NotNull(await load);
        }
    }
}
