using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Diagnostics;
using CommonUtilities;

namespace AnSAM.Services
{
    /// <summary>
    /// Downloads and caches the global game list.
    /// </summary>
    public static class GameListService
    {
        private const string GameListUrl = "https://gib.me/sam/games.xml";
        private const int MaxSizeBytes = 4 * 1024 * 1024; // 4MB
        private const string CacheFileName = "games.xml";
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

        // Time without receiving any data, not a limit on the whole download: the file is about
        // 2 MB, which a slow but working connection may need longer for.
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Raised with a value from 0 to 100 representing download progress.
        /// </summary>
        public static event Action<double>? ProgressChanged;

        /// <summary>
        /// Raised with a textual status update suitable for a status bar.
        /// </summary>
        public static event Action<string>? StatusChanged;

        /// <summary>
        /// Represents a parsed game entry from the downloaded game list.
        /// </summary>
        public readonly record struct GameInfo(int Id, string Name, string Type);

        /// <summary>
        /// Parsed list of games from the downloaded XML.
        /// </summary>
        public static IReadOnlyList<GameInfo> Games { get; private set; } = Array.Empty<GameInfo>();

        /// <summary>
        /// Downloads the game list, applying caching and validation rules.
        /// </summary>
        /// <param name="baseDir">Directory to store cached data.</param>
        /// <param name="http">HttpClient used for downloading.</param>
        /// <param name="timeProvider">Clock for the stall timeout; the system clock when null.</param>
        /// <exception cref="GameListDownloadException">The download, the cache and the embedded list all failed.</exception>
        public static async Task<byte[]> LoadAsync(string baseDir, HttpClient http, TimeProvider? timeProvider = null)
        {
            Directory.CreateDirectory(baseDir);
            var cachePath = Path.Combine(baseDir, CacheFileName);

            try
            {
                if (TryGetValidCache(cachePath, out var cached))
                {
                    ValidateAndParse(cached);
                    ReportStatus("Using cached game list...");
#if DEBUG
                    AppLogger.LogDebug($"Using cached game list at {cachePath}");
#endif
                    ReportProgress(100);
                    return cached;
                }
            }
            catch (Exception ex)
            {
                // A damaged cache must not block every launch until it is 30 minutes old.
                AppLogger.LogDebug($"Cached game list '{cachePath}' is unusable, downloading instead: {ex.GetType().Name} - {ex.Message}");
            }

            ReportStatus("Downloading game list...");
#if DEBUG
            AppLogger.LogDebug($"Downloading game list from {GameListUrl} to {cachePath}");
#endif

            byte[] data;
            try
            {
                // With ResponseHeadersRead, HttpClient.Timeout ends once the headers arrive, so a
                // transfer that stalls in the body would otherwise hang forever.
                using var stall = new CancellationTokenSource(StallTimeout, timeProvider ?? TimeProvider.System);

                using var response = await http.GetAsync(GameListUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                await using var network = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await using var ms = new MemoryStream();

                var buffer = new byte[81920];
                int total = 0;
                int read;
                while ((read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    total += read;
                    if (total > MaxSizeBytes)
                    {
                        throw new InvalidOperationException("Game list exceeds 4 MB limit.");
                    }
                    ms.Write(buffer, 0, read);
                    if (totalBytes > 0)
                    {
                        ReportProgress((double)total / totalBytes * 100);
                    }
                }

                data = ms.ToArray();
                ValidateAndParse(data);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                or XmlException or InvalidDataException or InvalidOperationException)
            {
                // Includes a 200 reply that is not the list, such as a captive portal's page.
                AppLogger.LogDebug($"Game list download failed: {ex.GetType().Name} - {ex.Message}");
                return HandleDownloadFailure(cachePath, ex);
            }

            // Per-process temp name: a fixed ".tmp" collides when more than one AchievoLab
            // executable refreshes the cache at the same time.
            var tempPath = $"{cachePath}.{Environment.ProcessId}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, data).ConfigureAwait(false);
                if (File.Exists(cachePath))
                {
                    File.Replace(tempPath, cachePath, null);
                }
                else
                {
                    File.Move(tempPath, cachePath);
                }
#if DEBUG
                AppLogger.LogDebug($"Game list saved to {cachePath}");
#endif
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch { }

                // data already parsed cleanly above, so failing to persist the cache must not
                // discard it — that would leave AnSAM with an empty game list and no way to
                // recover short of restarting.
                AppLogger.LogDebug($"Failed to cache game list to '{cachePath}': {ex.GetType().Name} - {ex.Message}");
            }
            ReportStatus("Game list downloaded.");
            ReportProgress(100);
            return data;
        }

        /// <summary>
        /// Falls back to a cached game list if the download fails.
        /// </summary>
        private static byte[] HandleDownloadFailure(string cachePath, Exception ex)
        {
            // Try local cache first (if exists and valid)
            if (File.Exists(cachePath))
            {
                try
                {
                    var fallback = File.ReadAllBytes(cachePath);
                    ValidateAndParse(fallback);
                    ReportStatus("Using cached game list due to download failure...");
                    ReportProgress(100);
                    return fallback;
                }
                catch
                {
                    // Ignore cache failures and try embedded resource
                }
            }

            // Try embedded fallback resource (from Assets/games.xml)
            try
            {
                var embeddedPath = Path.Combine(AppContext.BaseDirectory, "Assets", "games.xml");
                if (File.Exists(embeddedPath))
                {
                    var embedded = File.ReadAllBytes(embeddedPath);
                    ValidateAndParse(embedded);
                    ReportStatus("Using embedded game list (network unavailable)...");
                    ReportProgress(100);
#if DEBUG
                    AppLogger.LogDebug($"Using embedded fallback game list from {embeddedPath}");
#endif
                    return embedded;
                }
            }
#if DEBUG
            catch (Exception embeddedEx)
            {
                AppLogger.LogDebug($"Failed to load embedded game list: {embeddedEx.Message}");
            }
#else
            catch
            {
                // Fall through to throw below
            }
#endif

            throw new GameListDownloadException("Failed to download game list.", ex);
        }

        /// <summary>
        /// Determines whether a cached game list exists and is within the freshness window.
        /// </summary>
        private static bool TryGetValidCache(string cachePath, out byte[] data)
        {
            data = Array.Empty<byte>();
            if (!File.Exists(cachePath))
            {
                return false;
            }

            var info = new FileInfo(cachePath);
            if (DateTime.UtcNow - info.LastWriteTimeUtc > CacheDuration)
            {
                return false;
            }

            data = File.ReadAllBytes(cachePath);
            return true;
        }

        /// <summary>
        /// Validates the XML game list and populates <see cref="Games"/>.
        /// </summary>
        /// <exception cref="InvalidDataException">The document is well-formed but lists no games.</exception>
        private static void ValidateAndParse(byte[] data)
        {
            using var ms = new MemoryStream(data);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            using var reader = XmlReader.Create(ms, settings);
            reader.MoveToContent();

            var parsed = new List<GameInfo>();
            if (reader.ReadToDescendant("game"))
            {
                while (reader.NodeType == XmlNodeType.Element && reader.Name == "game")
                {
                    var raw = reader.ReadElementContentAsString().Trim();
                    if (string.IsNullOrEmpty(raw))
                    {
#if DEBUG
                        AppLogger.LogDebug("Skipping empty <game> entry in XML");
#endif
                        reader.MoveToContent();
                        continue;
                    }

                    if (int.TryParse(raw, out int id) && id > 0)
                    {
                        parsed.Add(new GameInfo(id, string.Empty, string.Empty));
                    }
#if DEBUG
                    else
                    {
                        AppLogger.LogDebug($"Invalid game id '{raw}' in XML");
                    }
#endif
                    reader.MoveToContent();
                }
            }

            if (parsed.Count == 0)
            {
                throw new InvalidDataException("The game list contains no games.");
            }

            Games = parsed;
#if DEBUG
            AppLogger.LogDebug($"Parsed {Games.Count} games from XML");
            if (Games.Count > 0)
            {
                var sample = string.Join(", ", Games.Take(20).Select(g => g.Id));
                AppLogger.LogDebug($"Sample game IDs: {sample}{(Games.Count > 20 ? ", ..." : string.Empty)}");
            }
#endif
        }

        /// <summary>
        /// Raises the <see cref="ProgressChanged"/> event.
        /// </summary>
        private static void ReportProgress(double value) => ProgressChanged?.Invoke(value);

        /// <summary>
        /// Raises the <see cref="StatusChanged"/> event.
        /// </summary>
        private static void ReportStatus(string message) => StatusChanged?.Invoke(message);
    }

    public sealed class GameListDownloadException : Exception
    {
        public GameListDownloadException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}

