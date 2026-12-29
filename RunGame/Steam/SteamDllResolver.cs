using System.Runtime.InteropServices;

namespace RunGame.Steam
{
    /// <summary>
    /// Registers the steamclient64.dll import resolver for the RunGame assembly.
    /// .NET allows only one resolver per assembly, so registration happens once.
    /// </summary>
    internal static class SteamDllResolver
    {
        private static volatile bool _registered;
        private static readonly object _lock = new();

        internal static void EnsureRegistered()
        {
            if (_registered) return;
            lock (_lock)
            {
                if (_registered) return;
                NativeLibrary.SetDllImportResolver(
                    typeof(SteamDllResolver).Assembly, CommonUtilities.SteamPathResolver.ResolveSteamClientDll);
                _registered = true;
            }
        }
    }
}
