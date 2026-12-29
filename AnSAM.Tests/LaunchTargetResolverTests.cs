using System;
using System.IO;
using System.Linq;
using AnSAM.Services;
using Xunit;

namespace AnSAM.Tests
{
    public class LaunchTargetResolverTests : IDisposable
    {
        private static readonly LaunchCandidate SteamFallback = new("steam://run/400");

        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"LaunchTargetResolverTests_{Guid.NewGuid()}");

        public LaunchTargetResolverTests() => Directory.CreateDirectory(_dir);

        public void Dispose() => Directory.Delete(_dir, true);

        [Theory]
        [InlineData("steam://rungameid/400")]
        [InlineData("STEAM://run/400")]
        [InlineData("com.epicgames.launcher://apps/abc?action=launch")]
        [InlineData("uplay://launch/1/0")]
        [InlineData("origin://launchgame/1")]
        [InlineData("origin2://game/launch")]
        [InlineData("https://example.com/play")]
        public void KnownLauncherUri_IsAllowed(string uri)
        {
            Assert.True(LaunchTargetResolver.IsAllowedUri(uri));
            Assert.Equal(new[] { new LaunchCandidate(uri), SteamFallback }, Resolve(uriScheme: uri));
        }

        [Theory]
        [InlineData("file:///C:/Windows/System32/cmd.exe")]
        [InlineData("C:\\Windows\\System32\\cmd.exe")]
        [InlineData("\\\\server\\share\\evil.exe")]
        [InlineData("javascript:alert(1)")]
        [InlineData("vbscript:msgbox(1)")]
        [InlineData("data:text/html,x")]
        [InlineData("ms-settings:display")]
        [InlineData("search-ms:query=x")]
        [InlineData("steamx://run/400")]
        [InlineData("cmd.exe")]
        [InlineData("/run/400")]
        [InlineData("steam")]
        [InlineData("steam /run/400")]
        public void OtherUri_IsSkipped(string uri)
        {
            Assert.False(LaunchTargetResolver.IsAllowedUri(uri));
            Assert.Equal(new[] { SteamFallback }, Resolve(uriScheme: uri));
        }

        [Theory]
        [InlineData("game.exe")]
        [InlineData("GAME.EXE")]
        public void ExistingExe_IsAllowedWithArguments(string name)
        {
            var exe = CreateFile(name);

            Assert.Equal(new[] { new LaunchCandidate(exe, "-windowed"), SteamFallback }, Resolve(exePath: exe, arguments: "-windowed"));
        }

        [Theory]
        [InlineData("game.bat")]
        [InlineData("game.cmd")]
        [InlineData("game.ps1")]
        [InlineData("game.lnk")]
        [InlineData("game.exe.txt")]
        [InlineData("game")]
        public void ExistingFileThatIsNotExe_IsSkipped(string name)
        {
            Assert.Equal(new[] { SteamFallback }, Resolve(exePath: CreateFile(name)));
        }

        [Fact]
        public void MissingOrInvalidExePath_IsSkipped()
        {
            var directory = Path.Combine(_dir, "folder.exe");
            Directory.CreateDirectory(directory);

            Assert.Equal(new[] { SteamFallback }, Resolve(exePath: Path.Combine(_dir, "missing.exe")));
            Assert.Equal(new[] { SteamFallback }, Resolve(exePath: directory));
            Assert.Equal(new[] { SteamFallback }, Resolve(exePath: "bad\0name.exe"));
            Assert.Equal(new[] { SteamFallback }, Resolve(exePath: "https://example.com/game.exe"));
        }

        [Fact]
        public void RelativeExePath_IsStartedAsTheFileThatWasChecked()
        {
            var exe = CreateFile("game.exe");
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, _dir) + "\\.\\game.exe";

            Assert.Equal(exe, Resolve(exePath: relative).First().FileName);
        }

        [Fact]
        public void Candidates_AreUriThenExeThenSteam()
        {
            var exe = CreateFile("game.exe");

            Assert.Equal(
                new[] { new LaunchCandidate("uplay://launch/1/0"), new LaunchCandidate(exe, "-a"), SteamFallback },
                Resolve("uplay://launch/1/0", exe, "-a"));
        }

        [Fact]
        public void DisallowedUri_StillTriesTheExe()
        {
            var exe = CreateFile("game.exe");

            Assert.Equal(new[] { new LaunchCandidate(exe), SteamFallback }, Resolve("file:///C:/x.exe", exe));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void NoLaunchInformation_UsesSteam(string? blank)
        {
            Assert.Equal(new[] { SteamFallback }, Resolve(blank, blank, blank));
        }

        private static LaunchCandidate[] Resolve(string? uriScheme = null, string? exePath = null, string? arguments = null) =>
            LaunchTargetResolver.GetCandidates(uriScheme, exePath, arguments, 400).ToArray();

        // Only the name matters; nothing is started.
        private string CreateFile(string name)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllText(path, string.Empty);
            return path;
        }
    }
}
