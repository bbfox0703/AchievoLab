using CommonUtilities;
using Microsoft.Win32;
using Xunit;

namespace CommonUtilities.Tests
{
    public class SteamPathResolverTests
    {
        [Fact]
        public void MachineWideInstallPathWins()
        {
            var path = SteamPathResolver.ResolveInstallPath((hive, view, name) =>
                hive == RegistryHive.CurrentUser ? "d:/other/steam"
                : view == RegistryView.Registry32 && name == "InstallPath" ? @"C:\Program Files (x86)\Steam"
                : null);

            Assert.Equal(@"C:\Program Files (x86)\Steam", path);
        }

        /// <summary>
        /// Steam's per-user key has no InstallPath, only SteamPath, and writes it with forward
        /// slashes that AddDllDirectory does not accept.
        /// </summary>
        [Fact]
        public void FallsBackToThePerUserSteamPath()
        {
            var path = SteamPathResolver.ResolveInstallPath((hive, _, name) =>
                hive == RegistryHive.CurrentUser && name == "SteamPath" ? "c:/program files (x86)/steam" : null);

            Assert.Equal(@"c:\program files (x86)\steam", path);
        }

        [Fact]
        public void ReturnsNullWhenSteamIsNotRegistered()
        {
            Assert.Null(SteamPathResolver.ResolveInstallPath((_, _, _) => null));
        }
    }
}
