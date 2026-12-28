using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommonUtilities;

namespace AnSAM.Services
{
    /// <summary>
    /// Provides helpers to launch games via URI schemes or executable paths.
    /// </summary>
    public static class GameLauncher
    {
        private static string? _runGameFullPath = null;

        /// <summary>
        /// Initializes the GameLauncher by locating RunGame.exe.
        /// Should be called once during application startup.
        /// </summary>
        public static void Initialize()
        {
            var relativePath = Path.Combine(AppContext.BaseDirectory, "..", "RunGame", "RunGame.exe");
            var fullPath = Path.GetFullPath(relativePath);

            if (File.Exists(fullPath))
            {
                _runGameFullPath = fullPath;
                AppLogger.LogDebug($"GameLauncher initialized: RunGame.exe found at {fullPath}");
            }
            else
            {
                _runGameFullPath = null;
                AppLogger.LogDebug($"GameLauncher initialized: RunGame.exe NOT found at {fullPath}");
            }
        }

        /// <summary>
        /// Indicates whether the bundled achievement manager executable is available.
        /// </summary>
        public static bool IsManagerAvailable => _runGameFullPath != null;

        /// <summary>
        /// Launches the given <see cref="GameItem"/> by trying, in order:
        /// 1. The game's custom URI scheme.
        /// 2. The game's executable path and arguments.
        /// 3. Falling back to the Steam URI scheme using the game's ID.
        /// </summary>
        /// <param name="item">Game item containing launch information.</param>
        /// <returns>True if one of the launch targets was started.</returns>
        public static bool Launch(GameItem item)
        {
            if (item == null)
            {
                AppLogger.LogDebug("Launch: item is null");
                return false;
            }

            AppLogger.LogDebug($"Launch: Attempting to launch game {item.ID} ({item.Title})");

            foreach (var target in LaunchTargetResolver.GetCandidates(item.UriScheme, item.ExePath, item.Arguments, item.ID))
            {
                if (TryStart(target.FileName, target.Arguments))
                {
                    return true;
                }
            }

            AppLogger.LogDebug($"Launch: No launch target could be started for {item.ID}");
            return false;
        }

        /// <summary>
        /// Launches the bundled achievement manager for the given <see cref="GameItem"/>.
        /// </summary>
        /// <param name="item">Game item containing launch information.</param>
        /// <returns>True if the achievement manager was started.</returns>
        public static bool LaunchAchievementManager(GameItem item)
        {
            if (item == null)
            {
                AppLogger.LogDebug("LaunchAchievementManager: item is null");
                return false;
            }

            AppLogger.LogDebug($"LaunchAchievementManager: Attempting to launch for game {item.ID} ({item.Title})");

            if (_runGameFullPath == null)
            {
                AppLogger.LogDebug("LaunchAchievementManager: RunGame.exe not available");
                return false;
            }

            return TryStart(_runGameFullPath, item.ID.ToString(CultureInfo.InvariantCulture));
        }

        private static bool TryStart(string fileName, string? arguments = null)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    UseShellExecute = true
                };
                if (!string.IsNullOrWhiteSpace(arguments))
                {
                    startInfo.Arguments = arguments;
                }

                AppLogger.LogDebug($"TryStart: FileName={fileName}, Arguments={arguments ?? "(none)"}");
                // Dispose immediately: AnSAM never monitors the child, and Process only closes the
                // OS handle on an explicit Dispose — its finalizer does not.
                // A null Process is not a failure: an already running Steam handles the URI itself.
                using (Process.Start(startInfo)) { }
                AppLogger.LogDebug($"TryStart: Process started successfully");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"TryStart: Failed to start process - {ex.Message}");
                // Ignore launch failures and allow fallback.
            }

            return false;
        }
    }
}

