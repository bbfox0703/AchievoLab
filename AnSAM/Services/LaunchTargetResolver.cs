using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using CommonUtilities;

namespace AnSAM.Services
{
    /// <summary>
    /// Something the shell can be asked to start: a URI or an executable path.
    /// </summary>
    public readonly record struct LaunchCandidate(string FileName, string? Arguments = null);

    /// <summary>
    /// Decides what may be started for a game, and in which order.
    /// </summary>
    /// <remarks>
    /// Candidates are started through the shell, which opens anything it has a handler for,
    /// so only known launcher schemes and existing .exe files are let through.
    /// </remarks>
    public static class LaunchTargetResolver
    {
        private static readonly HashSet<string> AllowedSchemes = new(StringComparer.OrdinalIgnoreCase)
        {
            "steam", "http", "https", "com.epicgames.launcher", "uplay", "origin", "origin2"
        };

        /// <summary>
        /// Lists the allowed launch targets in the order to try them: the game's URI, its executable
        /// with arguments, and always last the Steam run URI. Targets that are not allowed are skipped.
        /// </summary>
        public static IEnumerable<LaunchCandidate> GetCandidates(string? uriScheme, string? exePath, string? arguments, int appId)
        {
            if (!string.IsNullOrWhiteSpace(uriScheme))
            {
                if (IsAllowedUri(uriScheme))
                {
                    yield return new LaunchCandidate(uriScheme);
                }
                else
                {
                    AppLogger.LogDebug($"Launch: URI scheme not allowed: {uriScheme}");
                }
            }

            if (!string.IsNullOrWhiteSpace(exePath))
            {
                if (TryGetAllowedExePath(exePath, out var fullPath))
                {
                    yield return new LaunchCandidate(fullPath, arguments);
                }
                else
                {
                    AppLogger.LogDebug($"Launch: Executable path not allowed: {exePath}");
                }
            }

            yield return new LaunchCandidate($"steam://run/{appId.ToString(CultureInfo.InvariantCulture)}");
        }

        /// <summary>
        /// Checks that the text is an absolute URI with a known launcher scheme.
        /// </summary>
        public static bool IsAllowedUri(string uriText)
        {
            return Uri.TryCreate(uriText, UriKind.Absolute, out var uri) && AllowedSchemes.Contains(uri.Scheme);
        }

        /// <summary>
        /// Checks that the path names an existing .exe file.
        /// </summary>
        /// <param name="exePath">The path to check.</param>
        /// <param name="fullPath">
        /// The checked file. Start this one: the shell looks up a relative name in other folders too.
        /// </param>
        public static bool TryGetAllowedExePath(string exePath, out string fullPath)
        {
            try
            {
                fullPath = Path.GetFullPath(exePath);
                return fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath);
            }
            catch (Exception)
            {
                fullPath = string.Empty;
                return false;
            }
        }
    }
}
