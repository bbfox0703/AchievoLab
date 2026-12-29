using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Xml.Linq;
using CommonUtilities;

namespace AnSAM.Services
{
    /// <summary>
    /// Reads the localized game titles that MyOwnGames collects in steam_games.xml.
    /// </summary>
    public static class LocalizedTitleLoader
    {
        private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Loads the titles on the thread pool, so neither the lock wait nor the parsing blocks the caller.
        /// </summary>
        /// <param name="steamGamesXmlPath">Path of steam_games.xml.</param>
        /// <param name="lockTimeout">Maximum time to wait for the file's lock (5 seconds when null).</param>
        /// <returns>
        /// Titles by language for each App ID, or null if the file could not be read;
        /// the caller should then keep the titles it already has.
        /// </returns>
        public static Task<Dictionary<int, Dictionary<string, string>>?> LoadAsync(string steamGamesXmlPath, TimeSpan? lockTimeout = null)
        {
            return Task.Run(() => LoadCoreAsync(steamGamesXmlPath, lockTimeout ?? DefaultLockTimeout));
        }

        private static async Task<Dictionary<int, Dictionary<string, string>>?> LoadCoreAsync(string path, TimeSpan lockTimeout)
        {
            try
            {
                if (!File.Exists(path))
                {
                    AppLogger.LogDebug("steam_games.xml not found, using English titles only");
                    return null;
                }

                // MyOwnGames rewrites this whole file every 100 games while it runs, so reading it
                // unlocked can land mid-write and throw.
                using var fileLock = new CrossProcessFileLock(path);
                if (!await fileLock.TryAcquireAsync(lockTimeout).ConfigureAwait(false))
                {
                    AppLogger.LogDebug("steam_games.xml is locked by another process; keeping the current localized titles.");
                    return null;
                }

                var titlesByApp = Parse(XDocument.Load(path));
                AppLogger.LogDebug($"Loaded localized titles from {path} for {titlesByApp.Count} games");
                return titlesByApp;
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error loading localized titles: {ex.Message}");
                return null;
            }
        }

        private static Dictionary<int, Dictionary<string, string>> Parse(XDocument doc)
        {
            const string namePrefix = "Name_";
            var titlesByApp = new Dictionary<int, Dictionary<string, string>>();
            if (doc.Root == null) return titlesByApp;

            foreach (var gameElement in doc.Root.Elements("Game"))
            {
                if (!int.TryParse(gameElement.Attribute("AppID")?.Value, out var appId))
                    continue;

                var titles = new Dictionary<string, string>();
                foreach (var nameElement in gameElement.Elements())
                {
                    var elementName = nameElement.Name.LocalName;
                    if (elementName.StartsWith(namePrefix, StringComparison.Ordinal) && !string.IsNullOrEmpty(nameElement.Value))
                    {
                        titles[elementName.Substring(namePrefix.Length)] = nameElement.Value;
                    }
                }

                if (titles.Count > 0)
                {
                    titlesByApp[appId] = titles;
                }
            }

            return titlesByApp;
        }
    }
}
