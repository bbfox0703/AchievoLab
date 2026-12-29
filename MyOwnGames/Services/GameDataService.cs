using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using CommonUtilities;

namespace MyOwnGames.Services
{
    /// <summary>
    /// Manages persistent storage of Steam game data in XML format with multi-language support.
    /// Provides thread-safe and cross-process file access using semaphores and file locking.
    /// </summary>
    /// <remarks>
    /// This service stores game data in %LOCALAPPDATA%\AchievoLab\cache\steam_games.xml.
    /// The XML format supports:
    /// - Multiple languages (stores English names + language-specific names)
    /// - Batch merges (adds or updates games and keeps the names already stored in other languages)
    /// - Metadata tracking (Steam ID, export date, API key hash)
    ///
    /// The names can take hours of throttled requests to collect, so the file is never edited in
    /// place and never deleted: each write goes to a temporary file that then replaces it, and a
    /// file that belongs to another account or cannot be parsed is renamed and kept.
    ///
    /// Thread safety is ensured via in-process semaphore and cross-process file locking.
    /// Read operations have 30-second timeout, write operations have 60-second timeout.
    /// </remarks>
    public class GameDataService
    {
        private const string ExportDateFormat = "yyyy-MM-dd HH:mm:ss";
        private const int MoveAttempts = 5;
        private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// Full path to the XML file storing game data.
        /// </summary>
        private readonly string _xmlFilePath;

        /// <summary>
        /// In-process semaphore ensuring only one thread accesses the file at a time.
        /// Prevents race conditions within the same process.
        /// </summary>
        private readonly SemaphoreSlim _fileLock = new(1, 1);

        /// <summary>
        /// Cross-process file lock preventing concurrent access from AnSAM and other MyOwnGames instances.
        /// </summary>
        private readonly CrossProcessFileLock _crossProcessLock;

        /// <summary>
        /// Initializes a new instance of <see cref="GameDataService"/> for the user's
        /// %LOCALAPPDATA%\AchievoLab\cache folder.
        /// </summary>
        public GameDataService()
            : this(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AchievoLab", "cache"))
        {
        }

        /// <summary>
        /// Initializes a new instance of <see cref="GameDataService"/> that keeps steam_games.xml in
        /// <paramref name="cacheDirectory"/>, which is created if needed.
        /// </summary>
        public GameDataService(string cacheDirectory)
        {
            Directory.CreateDirectory(cacheDirectory);
            _xmlFilePath = Path.Combine(cacheDirectory, "steam_games.xml");
            _crossProcessLock = new CrossProcessFileLock(_xmlFilePath);
        }

        /// <summary>
        /// Runs <paramref name="action"/> on the thread pool while holding both locks.
        /// </summary>
        /// <exception cref="TimeoutException">The cross-process lock was not free within <paramref name="timeout"/>.</exception>
        private async Task<T> WithFileLockAsync<T>(TimeSpan timeout, Func<T> action)
        {
            await _fileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await using var lockHandle = await _crossProcessLock.AcquireHandleAsync(timeout).ConfigureAwait(false);
                if (!lockHandle.IsAcquired)
                {
                    throw new TimeoutException("steam_games.xml is in use by another process.");
                }
                return await Task.Run(action).ConfigureAwait(false);
            }
            finally
            {
                _fileLock.Release();
            }
        }

        private Task<T> WithReadLockAsync<T>(Func<T> action) => WithFileLockAsync(TimeSpan.FromSeconds(30), action);

        private Task<T> WithWriteLockAsync<T>(Func<T> action) => WithFileLockAsync(TimeSpan.FromSeconds(60), action);

        /// <summary>
        /// Adds games to the XML file, or updates those it already has.
        /// </summary>
        /// <param name="games">Collection of Steam games to append or update.</param>
        /// <param name="steamId64">Steam ID of the user who owns these games.</param>
        /// <param name="apiKey">Steam Web API key (will be masked for privacy).</param>
        /// <param name="language">Target language for localized names (default: "english").</param>
        /// <returns>A task representing the asynchronous batch append operation.</returns>
        /// <exception cref="InvalidOperationException">The file belongs to another account.</exception>
        /// <remarks>
        /// This method:
        /// - Loads existing XML or creates new if file doesn't exist
        /// - For each game, either updates existing entry or creates new one
        /// - Preserves existing language-specific names when adding new language data
        /// - Updates metadata (Steam ID, export date, total count)
        /// - Replaces the file atomically
        ///
        /// Multi-language support: Games can have multiple Name_{language} elements.
        /// For example, Name_english, Name_tchinese, Name_japanese.
        /// </remarks>
        public async Task AppendGamesAsync(IEnumerable<SteamGame> games, string steamId64, string apiKey, string language = "english")
        {
            var gamesList = games.ToList();
            if (gamesList.Count == 0)
                return;

            await WithWriteLockAsync(() =>
            {
                var doc = LoadForWriting();
                var root = doc.Root!;

                // Callers archive another account's list first. Merging into it would leave both
                // accounts' games in one file with no way to tell them apart.
                if (BelongsToOtherAccount(root, steamId64))
                {
                    throw new InvalidOperationException("The saved game list belongs to another Steam account.");
                }

                // Update metadata
                root.SetAttributeValue("SteamID64", steamId64);
                root.SetAttributeValue("SteamIdHash", GetSteamIdHash(steamId64));
                root.SetAttributeValue("ExportDate", DateTime.Now.ToString(ExportDateFormat, CultureInfo.InvariantCulture));
                root.SetAttributeValue("Language", language);
                root.SetAttributeValue("ApiKeyHash", GetApiKeyHash(apiKey));

                // Process all games in batch
                foreach (var game in gamesList)
                {
                    // Check if game already exists
                    var element = root.Elements("Game")
                        .FirstOrDefault(x => x.Attribute("AppID")?.Value == game.AppId.ToString(CultureInfo.InvariantCulture));

                    if (element == null)
                    {
                        element = new XElement("Game", new XAttribute("AppID", game.AppId));
                        root.Add(element);
                    }

                    element.SetAttributeValue("PlaytimeForever", game.PlaytimeForever);
                    element.SetElementValue("NameEN", RemoveInvalidXmlChars(game.NameEn));
                    element.SetElementValue($"Name_{language}", RemoveInvalidXmlChars(game.NameLocalized));
                    element.SetElementValue("IconURL", RemoveInvalidXmlChars(game.IconUrl));
                }

                // Update total count
                root.SetAttributeValue("TotalGames", root.Elements("Game").Count());

                SaveDocument(doc);
                AppLogger.LogDebug($"Batch appended {gamesList.Count} games to {_xmlFilePath}");
                return true;
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Loads the saved games for display. Returns an empty list if the file doesn't exist or
        /// cannot be read.
        /// </summary>
        public async Task<List<MultiLanguageGameData>> LoadGamesWithLanguagesAsync()
        {
            try
            {
                return await WithReadLockAsync(() =>
                    File.Exists(_xmlFilePath) ? ReadGames(XDocument.Load(_xmlFilePath).Root) : new List<MultiLanguageGameData>())
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"Error loading saved games from {_xmlFilePath}", ex);
                return new List<MultiLanguageGameData>();
            }
        }

        /// <summary>
        /// Loads the saved games that a scan for <paramref name="steamId64"/> can build on.
        /// </summary>
        /// <returns>
        /// The games and false, or an empty list and true when the file belongs to another account.
        /// </returns>
        /// <remarks>
        /// Throws when the file exists but cannot be read right now. Reporting it as empty instead
        /// would hide whose list it is and repeat hours of lookups. An unparseable file does count
        /// as empty: the next write sets it aside.
        /// </remarks>
        public Task<(List<MultiLanguageGameData> Games, bool BelongsToOtherAccount)> LoadForScanAsync(string steamId64)
        {
            return WithReadLockAsync(() =>
            {
                if (!File.Exists(_xmlFilePath))
                    return (new List<MultiLanguageGameData>(), false);

                try
                {
                    var root = XDocument.Load(_xmlFilePath).Root;
                    return BelongsToOtherAccount(root, steamId64)
                        ? (new List<MultiLanguageGameData>(), true)
                        : (ReadGames(root), false);
                }
                catch (XmlException ex)
                {
                    AppLogger.LogError($"{_xmlFilePath} is damaged", ex);
                    return (new List<MultiLanguageGameData>(), false);
                }
            });
        }

        /// <summary>
        /// Renames the saved list out of the way if it belongs to an account other than
        /// <paramref name="steamId64"/>, so that a new list can be started.
        /// </summary>
        /// <returns>Path of the backup, or null if there was nothing to set aside.</returns>
        /// <remarks>Failures are thrown: carrying on would mix two accounts in one file.</remarks>
        public Task<string?> ArchiveOtherAccountAsync(string steamId64)
        {
            return WithWriteLockAsync(() =>
            {
                if (!File.Exists(_xmlFilePath))
                    return null;

                try
                {
                    if (!BelongsToOtherAccount(XDocument.Load(_xmlFilePath).Root, steamId64))
                        return null;
                }
                catch (XmlException)
                {
                    return null; // the next write sets a damaged file aside
                }

                return (string?)SetAside("backup");
            });
        }

        /// <summary>
        /// Retrieves metadata about the exported game data from the XML file.
        /// </summary>
        /// <returns>
        /// A <see cref="GameExportInfo"/> object containing metadata, or null if file doesn't exist or on error.
        /// </returns>
        public async Task<GameExportInfo?> GetExportInfoAsync()
        {
            try
            {
                return await WithReadLockAsync(() =>
                {
                    if (!File.Exists(_xmlFilePath))
                        return null;

                    var root = XDocument.Load(_xmlFilePath).Root;
                    if (root == null)
                        return null;

                    // A bad date or count must not hide the rest.
                    return new GameExportInfo
                    {
                        SteamId64 = root.Attribute("SteamID64")?.Value ?? "",
                        SteamIdHash = root.Attribute("SteamIdHash")?.Value ?? "",
                        ExportDate = DateTime.TryParseExact(root.Attribute("ExportDate")?.Value, ExportDateFormat,
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
                        TotalGames = ParseInt(root.Attribute("TotalGames")),
                        Language = root.Attribute("Language")?.Value ?? "english",
                        ApiKeyHash = root.Attribute("ApiKeyHash")?.Value ?? ""
                    };
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"Error reading export info from {_xmlFilePath}", ex);
                return null;
            }
        }

        /// <summary>
        /// Gets the full path to the XML file used for storing game data.
        /// </summary>
        public string GetXmlFilePath() => _xmlFilePath;

        /// <summary>
        /// Computes a SHA256 hash of the Steam ID.
        /// Used to verify data ownership without exposing the actual Steam ID.
        /// </summary>
        /// <param name="steamId64">Steam ID to hash (17-digit number).</param>
        /// <returns>Lowercase hexadecimal SHA256 hash of the Steam ID.</returns>
        public static string GetSteamIdHash(string steamId64) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(steamId64)));

        /// <summary>
        /// Creates a masked representation of the API key for privacy.
        /// Shows only first 4 and last 4 characters, masking the middle.
        /// </summary>
        /// <param name="apiKey">Steam Web API key to mask.</param>
        /// <returns>Masked API key in format "ABCD****WXYZ" or "****" if key is too short.</returns>
        private static string GetApiKeyHash(string apiKey)
        {
            // Simple hash for privacy - don't store actual API key
            return apiKey.Length > 8 ?
                $"{apiKey.Substring(0, 4)}****{apiKey.Substring(apiKey.Length - 4)}" :
                "****";
        }

        private static bool BelongsToOtherAccount(XElement? root, string steamId64)
        {
            var hash = root?.Attribute("SteamIdHash")?.Value;
            if (string.IsNullOrEmpty(hash))
            {
                // Without a hash, go by the ID. A file with neither has no known owner.
                var savedId = root?.Attribute("SteamID64")?.Value;
                return !string.IsNullOrEmpty(savedId) && savedId != steamId64;
            }

            return !string.Equals(hash, GetSteamIdHash(steamId64), StringComparison.OrdinalIgnoreCase);
        }

        private static List<MultiLanguageGameData> ReadGames(XElement? root)
        {
            var games = new List<MultiLanguageGameData>();

            foreach (var element in root?.Elements("Game") ?? Enumerable.Empty<XElement>())
            {
                // One unusable row must not hide the rest of the list.
                var appId = ParseInt(element.Attribute("AppID"));
                if (appId <= 0)
                    continue;

                var gameData = new MultiLanguageGameData
                {
                    AppId = appId,
                    PlaytimeForever = ParseInt(element.Attribute("PlaytimeForever")),
                    NameEn = element.Element("NameEN")?.Value ?? "",
                    IconUrl = element.Element("IconURL")?.Value ?? ""
                };

                // Load all language-specific names
                foreach (var nameElement in element.Elements().Where(e => e.Name.LocalName.StartsWith("Name_", StringComparison.Ordinal)))
                {
                    var language = nameElement.Name.LocalName.Substring(5); // Remove "Name_" prefix
                    gameData.LocalizedNames[language] = nameElement.Value;
                }

                // Legacy support - if NameLocalized exists, treat as unknown language
                var legacyLocalized = element.Element("NameLocalized")?.Value;
                if (!string.IsNullOrEmpty(legacyLocalized))
                {
                    gameData.LocalizedNames["legacy"] = legacyLocalized;
                }

                games.Add(gameData);
            }

            return games;
        }

        private static int ParseInt(XAttribute? attribute) =>
            int.TryParse(attribute?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

        /// <summary>
        /// Loads the document to update, or starts a new one. Call only while holding the write lock.
        /// </summary>
        private XDocument LoadForWriting()
        {
            if (File.Exists(_xmlFilePath))
            {
                try
                {
                    return XDocument.Load(_xmlFilePath);
                }
                catch (XmlException ex)
                {
                    // Only real damage counts. Any other exception may be a passing lock, and the
                    // data behind it is probably fine.
                    AppLogger.LogError($"{_xmlFilePath} is damaged; keeping it aside and starting a new list", ex);
                    SetAside("corrupt");
                }
            }

            return new XDocument(new XElement("SteamGames"));
        }

        /// <summary>
        /// Replaces the file with <paramref name="doc"/>. The old content stays in place until the
        /// new content is complete on disk. Call only while holding the write lock.
        /// </summary>
        private void SaveDocument(XDocument doc)
        {
            var tempPath = $"{_xmlFilePath}.{Environment.ProcessId}.tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    doc.Save(stream);
                    stream.Flush(flushToDisk: true);
                }
                MoveWithRetry(tempPath, _xmlFilePath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { AppLogger.LogDebug($"Could not delete {tempPath}: {ex.Message}"); }
                throw;
            }
        }

        /// <summary>
        /// Renames the file to a name that is not in use yet, so an earlier one is never replaced.
        /// </summary>
        private string SetAside(string reason)
        {
            var target = $"{_xmlFilePath}.{reason}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            var unique = target;
            for (int i = 2; File.Exists(unique); i++)
            {
                unique = $"{target}-{i}";
            }

            MoveWithRetry(_xmlFilePath, unique, overwrite: false);
            AppLogger.LogInfo($"Kept the previous {_xmlFilePath} as {unique}");
            return unique;
        }

        private static void MoveWithRetry(string source, string target, bool overwrite)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(source, target, overwrite);
                    return;
                }
                catch (Exception ex) when (attempt < MoveAttempts && ex is IOException or UnauthorizedAccessException)
                {
                    // Something that ignores the lock file, such as a virus scanner, has it open.
                    Thread.Sleep(MoveRetryDelay);
                }
            }
        }

        /// <summary>
        /// Drops the characters XML cannot hold. A single one in a game name makes the save fail.
        /// </summary>
        private static string RemoveInvalidXmlChars(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var clean = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (XmlConvert.IsXmlChar(text[i]))
                {
                    clean.Append(text[i]);
                }
                else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
                {
                    clean.Append(text[i]).Append(text[++i]);
                }
            }
            return clean.ToString();
        }
    }

    /// <summary>
    /// Contains metadata about an exported game collection from the XML file.
    /// Provides information about when and how the data was retrieved.
    /// </summary>
    public class GameExportInfo
    {
        /// <summary>
        /// Gets or sets the Steam ID (17-digit number) that owns these games.
        /// </summary>
        public string SteamId64 { get; set; } = "";

        /// <summary>
        /// Gets or sets the SHA256 hash of the Steam ID.
        /// </summary>
        public string SteamIdHash { get; set; } = "";

        /// <summary>
        /// Gets or sets the date and time when the game data was exported, or null if unknown.
        /// </summary>
        public DateTime? ExportDate { get; set; }

        /// <summary>
        /// Gets or sets the total number of games in the collection.
        /// </summary>
        public int TotalGames { get; set; }

        /// <summary>
        /// Gets or sets the language used for localized game names.
        /// Examples: "english", "tchinese", "japanese", "korean".
        /// </summary>
        public string Language { get; set; } = "english";

        /// <summary>
        /// Gets or sets the masked API key used for retrieval.
        /// Format: "ABCD****WXYZ" (only first and last 4 characters visible).
        /// </summary>
        public string ApiKeyHash { get; set; } = "";

        /// <summary>
        /// Builds the status text shown after the saved games were loaded at startup.
        /// </summary>
        public static string DescribeSavedGames(int count, GameExportInfo? info)
        {
            if (count == 0)
                return "Ready. Enter Steam API Key and SteamID to fetch your games.";

            var details = info?.ExportDate is { } date
                ? $" (exported: {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, language: {info.Language})"
                : "";
            return $"Loaded {count} saved games{details}";
        }
    }
}
