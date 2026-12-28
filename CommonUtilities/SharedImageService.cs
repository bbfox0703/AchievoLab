using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;

namespace CommonUtilities
{
    /// <summary>
    /// High-level image service providing multi-language support, intelligent caching, and CDN failover.
    /// Coordinates image downloads across Steam CDNs with rate limiting, concurrency control, and English fallback logic.
    /// </summary>
    /// <remarks>
    /// This service implements a three-layer caching strategy:
    /// <list type="number">
    /// <item>In-memory cache for immediate access to recently used images</item>
    /// <item>Disk cache with MIME validation</item>
    /// <item>Language-specific cache folders with English fallback support</item>
    /// </list>
    /// Features language switching with non-blocking downloads, preventing UI freezes during rapid language changes.
    /// <para>
    /// A language folder holds whatever the Store serves for that language. For a game without localized
    /// art that is the English image, stored again under the requested language: it is the right image to
    /// show, and caching it avoids asking the Store again on every start.
    /// </para>
    /// </remarks>
    public class SharedImageService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly GameImageCache _cache;
        private readonly bool _disposeHttpClient;
        private readonly ConcurrentDictionary<string, string> _imageCache = new();
        private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _pendingRequests = new();
        private readonly HashSet<string> _completedEvents = new();
        private readonly object _eventLock = new();
        private CancellationTokenSource _cts = new();
        private string _currentLanguage = "english";
        private int _requestCount = 0;
        private volatile bool _disposed = false;

        // Concurrency limiter to prevent resource exhaustion
        private const int MAX_CONCURRENT_DOWNLOADS = 10;
        private const int MAX_PENDING_QUEUE_SIZE = 50; // Aggressively reduced from 100 to prevent WinUI 3 native crash
        private readonly SemaphoreSlim _downloadSemaphore = new(MAX_CONCURRENT_DOWNLOADS, MAX_CONCURRENT_DOWNLOADS);

        // CDN load balancer for intelligent CDN selection
        private readonly CdnLoadBalancer _cdnLoadBalancer;
        private static readonly TimeSpan MinCdnBlock = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MaxCdnBlock = TimeSpan.FromHours(1);

        private readonly StoreApiThrottle _storeApiThrottle;

        private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

        private static readonly JsonSerializerOptions JsonOptions =
            new() { TypeInfoResolver = StoreApiJsonContext.Default };

        /// <summary>
        /// Raised when an image download completes successfully (either from network or cache).
        /// </summary>
        /// <remarks>
        /// The event is triggered only once per unique appId-path combination to prevent duplicate notifications.
        /// Event handlers should not throw exceptions as errors are caught and logged.
        /// </remarks>
        public event Action<int, string?>? ImageDownloadCompleted;

        /// <summary>
        /// Initializes a new instance of the <see cref="SharedImageService"/> with HTTP client and optional cache.
        /// </summary>
        /// <param name="httpClient">The HTTP client to use for downloading images. Should be a shared singleton for connection pooling.</param>
        /// <param name="cache">Optional custom cache implementation. If null, creates default cache in %LOCALAPPDATA%/AchievoLab/ImageCache.</param>
        /// <param name="disposeHttpClient">Whether to dispose the HTTP client when this service is disposed. Set to true if passing a dedicated client.</param>
        /// <param name="storeApiThrottle">Throttle for Steam Store lookups. If null, uses the process-wide <see cref="StoreApiThrottle.Shared"/>.</param>
        public SharedImageService(HttpClient httpClient, GameImageCache? cache = null, bool disposeHttpClient = false, StoreApiThrottle? storeApiThrottle = null)
        {
            _storeApiThrottle = storeApiThrottle ?? StoreApiThrottle.Shared;
            _httpClient = httpClient;
            _disposeHttpClient = disposeHttpClient;
            _cdnLoadBalancer = new CdnLoadBalancer(maxConcurrentPerDomain: 4);

            if (cache != null)
            {
                _cache = cache;
            }
            else
            {
                var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AchievoLab", "ImageCache");
                _cache = new GameImageCache(baseDir, new ImageFailureTrackingService(), maxConcurrentRequestsPerDomain: 4);
            }
        }

        /// <summary>
        /// Switches the service to a new language, cancelling ongoing downloads and clearing language-specific caches.
        /// </summary>
        /// <param name="language">The new language code (e.g., "english", "tchinese", "japanese").</param>
        /// <remarks>
        /// This method waits up to 5 seconds for pending downloads to cancel gracefully before clearing caches.
        /// The old CancellationTokenSource is NOT disposed to prevent ObjectDisposedException in ongoing downloads.
        /// After switching, cached images from the previous language are invalidated to trigger reloads with correct language.
        /// </remarks>
        public async Task SetLanguage(string language)
        {
            if (_currentLanguage != language)
            {
                AppLogger.LogDebug($"Switching language from {_currentLanguage} to {language}. Pending requests: {_pendingRequests.Count}");

                // Cancel ongoing operations FIRST and keep _cts pointing at the cancelled instance
                // until pending requests settle, so nothing new starts before the caches are cleared.
                _cts.Cancel();

                // CRITICAL: Wait for all pending requests to actually finish or be cancelled
                // before clearing caches to prevent race conditions
                var pending = _pendingRequests.Values.Select(request => request.Value).ToArray();
                if (pending.Length > 0)
                {
                    AppLogger.LogDebug($"Waiting for {pending.Length} pending downloads to complete or cancel...");
                    try
                    {
                        // Wait up to 5 seconds for pending requests to complete/cancel
                        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(5000)).ConfigureAwait(false);
                        AppLogger.LogDebug($"Pending downloads completed or timed out");
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Exception while waiting for pending downloads: {ex.Message}");
                    }
                }

                // Now clear caches and reset state
                _imageCache.Clear();
                _pendingRequests.Clear();
                lock (_eventLock)
                {
                    _completedEvents.Clear();
                }

                // Replace CTS for new operations. Do NOT dispose the old CTS: pending downloads
                // that timed out at 5s may still hold its Token. GC will collect once they finish.
                _cts = new CancellationTokenSource();
                _currentLanguage = language;

                AppLogger.LogDebug($"Language switch completed. Reset state for {language}");
            }
        }

        /// <summary>
        /// Gets the currently active language code.
        /// </summary>
        /// <returns>The current language code (e.g., "english", "tchinese", "japanese").</returns>
        public string GetCurrentLanguage() => _currentLanguage;

        /// <summary>
        /// Gets the count of pending download requests currently in progress or queued.
        /// </summary>
        /// <returns>The number of pending image download requests.</returns>
        /// <remarks>
        /// Used for monitoring and preventing queue overflow. Requests are automatically cleaned up when completed.
        /// </remarks>
        public int GetPendingRequestsCount() => _pendingRequests.Count;

        /// <summary>
        /// Gets the number of available download slots before hitting the concurrency limit.
        /// </summary>
        /// <returns>The number of available download slots (0 to MAX_CONCURRENT_DOWNLOADS).</returns>
        /// <remarks>
        /// When this returns 0, new downloads will wait for existing downloads to complete.
        /// </remarks>
        public int GetAvailableDownloadSlots() => _downloadSemaphore.CurrentCount;

        /// <summary>
        /// Removes completed, cancelled, or faulted requests from the pending requests dictionary.
        /// </summary>
        /// <remarks>
        /// This method is called automatically every 50 requests and during language switches to prevent memory leaks.
        /// Stale requests are identified by checking their task completion status.
        /// </remarks>
        public void CleanupStaleRequests()
        {
            var staleKeys = new List<string>();
            foreach (var kvp in _pendingRequests)
            {
                if (kvp.Value.IsValueCreated && kvp.Value.Value.IsCompleted)
                {
                    staleKeys.Add(kvp.Key);
                }
            }

            foreach (var key in staleKeys)
            {
                _pendingRequests.TryRemove(key, out _);
            }

            if (staleKeys.Count > 0)
            {
                AppLogger.LogDebug($"Cleaned up {staleKeys.Count} stale pending requests. Remaining: {_pendingRequests.Count}");
            }
        }

        /// <summary>
        /// Checks whether an image for the specified app exists in the cache.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The language code to check.</param>
        /// <param name="checkEnglishFallback">Whether to check the English cache if language-specific image not found.</param>
        /// <returns>True if the image exists in cache; otherwise, false.</returns>
        public bool HasImage(int appId, string language, bool checkEnglishFallback = false)
        {
            return _cache.TryGetCachedPath(appId.ToString(), language, checkEnglishFallback) != null;
        }

        /// <summary>
        /// Checks whether an image for the specified app exists in the cache. Alias for <see cref="HasImage"/>.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The language code to check.</param>
        /// <param name="checkEnglishFallback">Whether to check the English cache if language-specific image not found.</param>
        /// <returns>True if the image exists in cache; otherwise, false.</returns>
        public bool IsImageCached(int appId, string language, bool checkEnglishFallback = false) => HasImage(appId, language, checkEnglishFallback);

        /// <summary>
        /// Gets the cached image path for an app without triggering a download.
        /// </summary>
        /// <param name="appId">Steam app ID</param>
        /// <param name="language">Language code (e.g., "english", "tchinese")</param>
        /// <param name="checkEnglishFallback">Whether to check English cache if language-specific image not found</param>
        /// <returns>Full path to cached image file, or null if not cached</returns>
        public string? TryGetCachedPath(int appId, string language, bool checkEnglishFallback = false)
        {
            return _cache.TryGetCachedPath(appId.ToString(), language, checkEnglishFallback);
        }

        /// <summary>
        /// Gets the cached or downloads the game image for the specified app and language.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">Optional language code. If null, uses the current language set via <see cref="SetLanguage"/>.</param>
        /// <returns>The full path to the cached or downloaded image, or path to fallback icon if download fails.</returns>
        /// <remarks>
        /// <para>This method implements an intelligent multi-step caching and download strategy:</para>
        /// <list type="number">
        /// <item>Checks in-memory cache for instant access</item>
        /// <item>Checks disk cache</item>
        /// <item>Skips download if recently failed (exponential back-off per app and language)</item>
        /// <item>Attempts language-specific download from multiple CDNs</item>
        /// <item>Falls back to the cached or downloaded English image if language-specific fails</item>
        /// <item>Returns hardcoded fallback icon as last resort</item>
        /// </list>
        /// <para>
        /// Queue overflow protection: If pending requests exceed MAX_PENDING_QUEUE_SIZE, attempts to return
        /// cached English image or fallback without starting a new download.
        /// </para>
        /// <para>
        /// Duplicate request protection: If a request for the same appId+language is already in progress,
        /// returns the existing task result instead of starting a duplicate download.
        /// </para>
        /// </remarks>
        public async Task<string?> GetGameImageAsync(int appId, string? language = null)
        {
            // Auto-cleanup stale pending requests every 20 calls for faster queue turnover
            if (Interlocked.Increment(ref _requestCount) % 20 == 0)
            {
                CleanupStaleRequests();
            }

            // Captured once: SetLanguage replaces _cts, and a request that outlives the switch must
            // still see that it was cancelled instead of recording a failed download.
            var token = _cts.Token;

            language ??= _currentLanguage;
            var cacheKey = $"{appId}_{language}";

            // Prevent queue overflow - if too many pending requests, try English fallback first
            if (_pendingRequests.Count >= MAX_PENDING_QUEUE_SIZE)
            {
                AppLogger.LogDebug($"Skipping image request for {appId} - queue full ({_pendingRequests.Count} pending)");

                // Try to use English fallback if requesting non-English language
                if (language != "english")
                {
                    var englishPath = _cache.TryGetCachedPath(appId.ToString(), "english", checkEnglishFallback: false);
                    if (!string.IsNullOrEmpty(englishPath) && File.Exists(englishPath))
                    {
                        AppLogger.LogDebug($"Queue full - using English fallback for {appId}");
                        return englishPath;
                    }
                }

                return GetFallbackImagePath();
            }

            // Join the request already in progress for this image, or start one. Lazy keeps two
            // callers racing here from both starting a download.
            var request = _pendingRequests.GetOrAdd(cacheKey, _ => new Lazy<Task<string?>>(
                () => Task.Run(() => GetGameImageInternalAsync(appId, language, cacheKey, token))));

            try
            {
                return await request.Value.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AppLogger.LogDebug($"Image request for {appId} cancelled");
                return GetFallbackImagePath();
            }
            finally
            {
                // Remove only this request: a newer one may already be registered under the key.
                _pendingRequests.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(cacheKey, request));
            }
        }

        /// <summary>
        /// Internal implementation of image retrieval with full caching and fallback logic.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The requested language code.</param>
        /// <param name="cacheKey">The cache key in format "appId_language".</param>
        /// <param name="token">The token this request was started with.</param>
        /// <returns>The path to the image file, or null if all retrieval attempts fail.</returns>
        /// <remarks>
        /// This method implements the retrieval strategy described in <see cref="GetGameImageAsync"/>.
        /// </remarks>
        private async Task<string?> GetGameImageInternalAsync(int appId, string language, string cacheKey, CancellationToken token)
        {
            // Check in-memory cache first
            if (_imageCache.TryGetValue(cacheKey, out var cached))
            {
                var outcome = ImageValidation.Validate(cached);
                if (outcome == ImageValidationOutcome.Valid)
                {
                    return cached;
                }

                // Only delete when the file was actually read and is not an image. Unreadable
                // means locked or access-denied — the bytes are very likely fine, and deleting on
                // that basis threw away good cached artwork and forced a re-download.
                if (outcome == ImageValidationOutcome.Invalid)
                {
                    try { File.Delete(cached); } catch { }
                    _imageCache.TryRemove(cacheKey, out _);
                    // Don't record as failed download - file was corrupted, not missing
                }
                else
                {
                    AppLogger.LogDebug($"Cached image '{cached}' could not be read this time; keeping it and retrying later.");
                    return cached;
                }
            }

            // Step 1: Check language-specific disk cache
            var diskCachedPath = _cache.TryGetCachedPath(appId.ToString(), language, checkEnglishFallback: false);
            if (!string.IsNullOrEmpty(diskCachedPath))
            {
                _imageCache[cacheKey] = diskCachedPath;
                TriggerImageDownloadCompletedEvent(appId, diskCachedPath);
                return diskCachedPath;
            }

            // Step 2: Download, unless this language is still backing off from an earlier failure
            if (_cache.ShouldSkipDownload(appId, language))
            {
                AppLogger.LogDebug($"Skipping {language} download for {appId} due to recent failure");
            }
            else
            {
                var downloadedPath = await TryDownloadImageAsync(appId, language, cacheKey, token).ConfigureAwait(false);
                if (downloadedPath != null)
                {
                    return downloadedPath;
                }
            }

            // Step 3: English fallback logic (only for non-English languages)
            if (!string.Equals(language, "english", StringComparison.OrdinalIgnoreCase))
            {
                return await TryEnglishFallbackAsync(appId, cacheKey, token).ConfigureAwait(false);
            }

            // If we reach here, English is unavailable - return fallback image
            return GetFallbackImagePath();
        }

        /// <summary>
        /// Downloads the image for one language and records the outcome of the whole attempt once.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The language code to download.</param>
        /// <param name="cacheKey">The in-memory cache key the result is stored under.</param>
        /// <param name="token">The token of the request this download belongs to.</param>
        /// <returns>The path to the downloaded image, or null if it could not be downloaded.</returns>
        /// <remarks>
        /// Queries the Steam Store API for the official header image URL, then tries that URL and the
        /// predictable CDN URLs. Enforces concurrency limits via semaphore to prevent resource exhaustion.
        /// The caller checks the failure back-off first.
        /// </remarks>
        private async Task<string?> TryDownloadImageAsync(int appId, string language, string cacheKey, CancellationToken token)
        {
            // Early exit if disposed
            if (_disposed) return null;

            // Wait for available download slot
            await _downloadSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Check again after acquiring semaphore in case Dispose was called while waiting
                if (_disposed) return null;

                AppLogger.LogDebug($"Starting download for {appId} ({language}) - Pending: {_pendingRequests.Count}, Available slots: {_downloadSemaphore.CurrentCount}");

                var store = await GetHeaderImageFromStoreApiAsync(appId, language, token).ConfigureAwait(false);
                var urlTiers = BuildUrlTiers(appId, language, store.HeaderUrl);
                var (result, allUrlsTried) = await TryDownloadWithCdnFailover(appId.ToString(), urlTiers, language, token).ConfigureAwait(false);

                if (!string.IsNullOrEmpty(result.Path))
                {
                    _cache.RemoveFailedRecord(appId, language);
                    _imageCache[cacheKey] = result.Path;
                    if (result.Downloaded)
                    {
                        TriggerImageDownloadCompletedEvent(appId, result.Path);
                    }
                    return result.Path;
                }

                if (token.IsCancellationRequested)
                {
                    AppLogger.LogDebug($"Download for {appId} ({language}) was cancelled, not recording failure");
                }
                else if (!store.Answered || !allUrlsTried)
                {
                    // The one working URL may be the one that was never learned or never tried, so
                    // this says nothing about whether the image exists.
                    AppLogger.LogDebug($"No {language} image for {appId} this time (Store answered: {store.Answered}, all URLs tried: {allUrlsTried}), not recording failure");
                }
                else
                {
                    _cache.RecordFailedDownload(appId, language);
                    AppLogger.LogDebug($"Failed to download {language} image for {appId}");
                }

                return null;
            }
            finally
            {
                try
                {
                    _downloadSemaphore.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Semaphore was disposed during language switch or shutdown, ignore
                    AppLogger.LogDebug($"SharedImageService semaphore already disposed, skipping release");
                }
            }
        }

        /// <summary>
        /// Attempts to use English image as fallback when language-specific image is unavailable.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="cacheKey">The cache key for storing the result.</param>
        /// <param name="token">The token of the request this fallback belongs to.</param>
        /// <returns>The path to the English image, or fallback icon if English is also unavailable.</returns>
        /// <remarks>
        /// Priority order: English cache → download English (unless it is backing off) → fallback icon.
        /// This ensures users see English images quickly while target language images are downloading in background.
        /// </remarks>
        private async Task<string?> TryEnglishFallbackAsync(int appId, string cacheKey, CancellationToken token)
        {
            var englishCachedPath = _cache.TryGetCachedPath(appId.ToString(), "english", checkEnglishFallback: false);
            if (!string.IsNullOrEmpty(englishCachedPath))
            {
                AppLogger.LogDebug($"Found English cached image for {appId}, using as fallback");
                _imageCache[cacheKey] = englishCachedPath;
                TriggerImageDownloadCompletedEvent(appId, englishCachedPath);
                return englishCachedPath;
            }

            // English has its own back-off. Going ahead regardless would record another failure on
            // every load and keep pushing the next retry away.
            if (_cache.ShouldSkipDownload(appId, "english"))
            {
                AppLogger.LogDebug($"Skipping English fallback download for {appId} due to recent failure");
            }
            else
            {
                var downloadedPath = await TryDownloadImageAsync(appId, "english", cacheKey, token).ConfigureAwait(false);
                if (downloadedPath != null)
                {
                    AppLogger.LogDebug($"Downloaded English image for {appId}");
                    return downloadedPath;
                }
            }

            // No English image available - show fallback icon
            AppLogger.LogDebug($"No English image available for {appId}, showing fallback icon");
            return GetFallbackImagePath();
        }

        /// <summary>
        /// Gets the path to the hardcoded fallback image shown when no game image is available.
        /// </summary>
        /// <returns>The path to Assets/no_icon.png, or null if the file doesn't exist.</returns>
        private string? GetFallbackImagePath()
        {
            var noIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "no_icon.png");
            return File.Exists(noIconPath) ? noIconPath : null;
        }

        /// <summary>
        /// Raises the <see cref="ImageDownloadCompleted"/> event with duplicate detection.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="path">The path to the downloaded or cached image.</param>
        /// <remarks>
        /// Uses a HashSet to track already-fired events and prevent duplicate notifications for the same appId-path combination.
        /// Catches and logs exceptions from event handlers to prevent crashes in the image service.
        /// </remarks>
        private void TriggerImageDownloadCompletedEvent(int appId, string? path)
        {
            var eventKey = $"{appId}_{path ?? "null"}";
            lock (_eventLock)
            {
                if (_completedEvents.Contains(eventKey))
                {
                    AppLogger.LogDebug($"Skipping duplicate ImageDownloadCompleted event for {appId}");
                    return;
                }
                _completedEvents.Add(eventKey);
            }

            try
            {
                ImageDownloadCompleted?.Invoke(appId, path);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in ImageDownloadCompleted event handler for {appId}: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                // Don't rethrow - event handler errors shouldn't crash the image service
            }
        }

        /// <summary>
        /// Outcome of a Store API lookup. A lookup that got no answer says nothing about the game,
        /// so it must not be confused with a game that has no header image.
        /// </summary>
        /// <param name="Answered">True if the Store answered, whether or not it knows a header image.</param>
        /// <param name="HeaderUrl">The header image URL, or null if there is none or it is unknown.</param>
        private readonly record struct StoreHeaderLookup(bool Answered, string? HeaderUrl);

        /// <summary>
        /// Queries the Steam Store API to get the official header image URL for a game.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The language code to request (e.g., "english", "tchinese").</param>
        /// <param name="cancellationToken">Cancellation token for request cancellation.</param>
        /// <returns>Whether the Store answered, and the header image URL with language parameter if it has one.</returns>
        /// <remarks>
        /// The Store API provides the most accurate image URLs but has rate limits, so calls go through
        /// <see cref="StoreApiThrottle"/>. This method handles common exceptions (HTTP errors, JSON
        /// parsing errors, timeouts) gracefully and reports them as "not answered".
        /// Appends language parameter to URL if not already present.
        /// </remarks>
        private async Task<StoreHeaderLookup> GetHeaderImageFromStoreApiAsync(int appId, string language, CancellationToken cancellationToken)
        {
            try
            {
                if (!await _storeApiThrottle.WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    AppLogger.LogDebug($"Skipping store API lookup for {appId}: the Store is refusing calls");
                    return new StoreHeaderLookup(false, null);
                }

                var storeApiUrl = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={language}";
                using var response = await _httpClient.GetAsync(storeApiUrl, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    AppLogger.LogDebug($"Store API returned {(int)response.StatusCode} for {appId} ({language})");
                    if (IsRefusal(response.StatusCode))
                    {
                        _storeApiThrottle.ReportRefused(GameImageCache.ParseRetryAfter(response));
                    }
                    return new StoreHeaderLookup(false, null);
                }

                var jsonContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var storeData = JsonSerializer.Deserialize(jsonContent, StoreApiJsonContext.Default.DictionaryStringStoreApiResponse);

                if (storeData == null || !storeData.TryGetValue(appId.ToString(), out var app))
                {
                    AppLogger.LogDebug($"Store API response for {appId} does not mention the app");
                    return new StoreHeaderLookup(false, null);
                }

                var header = app.Success ? app.Data?.HeaderImage : null;
                if (string.IsNullOrEmpty(header))
                {
                    return new StoreHeaderLookup(true, null);
                }

                if (!header.Contains("?"))
                {
                    header += $"?l={language}";
                }
                return new StoreHeaderLookup(true, header);
            }
            catch (HttpRequestException ex)
            {
                AppLogger.LogDebug($"Error fetching store API data for {appId}: {ex.Message}");
            }
            catch (JsonException ex)
            {
                AppLogger.LogDebug($"Malformed store API response for {appId}: {ex.Message}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                AppLogger.LogDebug($"Store API request for {appId} cancelled");
                throw;
            }
            catch (TaskCanceledException ex)
            {
                AppLogger.LogDebug($"Store API request for {appId} timed out: {ex.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Unexpected error parsing store API response for {appId}: {ex.Message}");
            }
            return new StoreHeaderLookup(false, null);
        }

        private static bool IsRefusal(HttpStatusCode? statusCode) =>
            statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden;

        /// <summary>
        /// Lists the URLs to try for an image, grouped into tiers. All of a tier is tried before the
        /// next one; the load balancer orders the URLs inside a tier.
        /// </summary>
        /// <param name="appId">The Steam application ID.</param>
        /// <param name="language">The language code of the image.</param>
        /// <param name="storeHeader">The header URL the Store returned, if any.</param>
        private static List<List<string>> BuildUrlTiers(int appId, string language, string? storeHeader)
        {
            var isEnglish = string.Equals(language, "english", StringComparison.OrdinalIgnoreCase);
            var fileName = isEnglish ? "header.jpg" : $"header_{language}.jpg";

            // Fastly is left out: it blocks clients that access it too many times.
            var staticUrls = new List<string>
            {
                $"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appId}/{fileName}",
                $"https://cdn.steamstatic.com/steam/apps/{appId}/{fileName}",
                $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/{fileName}",
            };

            if (storeHeader == null || !Uri.TryCreate(storeHeader, UriKind.Absolute, out var headerUri))
            {
                return new List<List<string>> { staticUrls };
            }

            // The Store's URL often is one of the predictable ones plus a query string.
            var headerWithoutQuery = headerUri.GetLeftPart(UriPartial.Path);
            staticUrls.RemoveAll(url => string.Equals(url, headerWithoutQuery, StringComparison.OrdinalIgnoreCase));

            // The Store's URL is the only one that works for apps whose assets live under a hashed
            // path, so it normally goes first. But without localized art the Store hands out the
            // plain English header.jpg; there, header_{language}.jpg must get its chance first or
            // the English image would be cached as the localized one.
            var headerFirst = isEnglish
                || Path.GetFileName(headerUri.AbsolutePath).Contains($"_{language}", StringComparison.OrdinalIgnoreCase)
                || HasHashedPath(headerUri);

            var headerTier = new List<string> { storeHeader };
            return headerFirst
                ? new List<List<string>> { headerTier, staticUrls }
                : new List<List<string>> { staticUrls, headerTier };
        }

        /// <summary>
        /// Checks for a content hash directory, as in ".../apps/{id}/{40 hex digits}/header.jpg".
        /// </summary>
        private static bool HasHashedPath(Uri uri) =>
            uri.Segments.Any(segment => segment.Length == 41 && segment[40] == '/' && segment.AsSpan(0, 40).IndexOfAnyExcept(HexDigits) < 0);

        /// <summary>
        /// Downloads an image, moving on to the next URL until one works or all have been tried.
        /// </summary>
        /// <param name="cacheKey">The cache key for storing the downloaded image.</param>
        /// <param name="urlTiers">The URLs to try, from <see cref="BuildUrlTiers"/>.</param>
        /// <param name="language">The language code for the image.</param>
        /// <param name="cancellationToken">Cancellation token for request cancellation.</param>
        /// <returns>
        /// The image result (empty path if nothing worked), and whether every URL was really requested.
        /// </returns>
        /// <remarks>
        /// Within a tier the best available CDN is selected based on:
        /// <list type="bullet">
        /// <item>Active request count (prefer less loaded CDNs)</item>
        /// <item>Success rate history</item>
        /// </list>
        /// A CDN that answers 429 or 403 is blocked for at least five minutes; its URLs are left out
        /// until then. Records success/failure metrics for each CDN to optimize future selections.
        /// Failure tracking is the caller's job: recorded per URL, the first failure would make the
        /// cache skip the remaining CDNs.
        /// </remarks>
        private async Task<(GameImageCache.ImageResult Result, bool AllUrlsTried)> TryDownloadWithCdnFailover(
            string cacheKey,
            List<List<string>> urlTiers,
            string language,
            CancellationToken cancellationToken)
        {
            var nothing = new GameImageCache.ImageResult(string.Empty, false);
            var allUrlsTried = true;
            var attempt = 0;
            var total = urlTiers.Sum(tier => tier.Count);

            foreach (var tier in urlTiers)
            {
                var remaining = new List<string>(tier);
                while (remaining.Count > 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return (nothing, false);
                    }

                    // Re-evaluated each time: another download may have got a CDN blocked meanwhile
                    var available = remaining.Where(url => !_cdnLoadBalancer.IsBlocked(new Uri(url).Host)).ToList();
                    if (available.Count == 0)
                    {
                        AppLogger.LogDebug($"Skipping {remaining.Count} URL(s) for {cacheKey} ({language}): CDN blocked");
                        allUrlsTried = false;
                        break;
                    }

                    var selectedUrl = _cdnLoadBalancer.SelectBestCdn(available);
                    remaining.Remove(selectedUrl);

                    var uri = new Uri(selectedUrl);
                    var domain = uri.Host;
                    _cdnLoadBalancer.IncrementActiveRequests(domain);

                    try
                    {
                        AppLogger.LogDebug($"Attempting download from {domain} (attempt {++attempt}/{total})");

                        var result = await _cache.GetImagePathAsync(
                            cacheKey,
                            uri,
                            language,
                            failureId: null,
                            cancellationToken,
                            checkEnglishFallback: false).ConfigureAwait(false);

                        if (!string.IsNullOrEmpty(result.Path))
                        {
                            _cdnLoadBalancer.RecordSuccess(domain);
                            AppLogger.LogDebug($"Successfully downloaded from {domain}");
                            return (result, allUrlsTried);
                        }

                        if (cancellationToken.IsCancellationRequested)
                        {
                            // The download was cut short, which says nothing about the CDN
                            return (nothing, false);
                        }

                        if (result.IsNotFound)
                        {
                            // 404 means the image doesn't exist at this URL - not a CDN failure
                            // Record as success since the CDN responded correctly
                            _cdnLoadBalancer.RecordSuccess(domain);
                            AppLogger.LogDebug($"Image not found on {domain} (404) - trying next URL");
                        }
                        else if (IsRefusal(result.StatusCode))
                        {
                            // Also counts as a failure in the CDN statistics
                            _cdnLoadBalancer.RecordBlockedDomain(domain, GetCdnBlockDuration(result.RetryAfter));
                            AppLogger.LogDebug($"CDN {domain} returned {result.StatusCode}, marking as blocked");
                        }
                        else
                        {
                            _cdnLoadBalancer.RecordFailure(domain);
                            AppLogger.LogDebug($"Download failed from {domain} (empty result)");
                        }
                    }
                    catch (Exception ex)
                    {
                        _cdnLoadBalancer.RecordFailure(domain);
                        AppLogger.LogDebug($"Download error from {domain}: {ex.Message}");
                    }
                    finally
                    {
                        _cdnLoadBalancer.DecrementActiveRequests(domain);
                    }
                }
            }

            // All URLs failed
            return (nothing, allUrlsTried);
        }

        private static TimeSpan GetCdnBlockDuration(TimeSpan? retryAfter)
        {
            var duration = retryAfter > MinCdnBlock ? retryAfter.Value : MinCdnBlock;
            return duration < MaxCdnBlock ? duration : MaxCdnBlock;
        }

        /// <summary>
        /// Gets statistics for all monitored CDNs.
        /// </summary>
        /// <returns>Dictionary mapping CDN domain to active request count, blocked status, and success rate.</returns>
        /// <remarks>
        /// Useful for monitoring CDN health and debugging download issues. Success rate is calculated as
        /// successful downloads / total attempts.
        /// </remarks>
        public Dictionary<string, (int Active, bool IsBlocked, double SuccessRate)> GetCdnStats()
        {
            return _cdnLoadBalancer.GetStats();
        }

        /// <summary>
        /// Clears cached images from memory and disk.
        /// </summary>
        /// <param name="specificLanguage">Optional language code to clear only that language's cache. If null, clears all languages.</param>
        /// <remarks>
        /// When clearing a specific language, only removes files from that language's cache folder.
        /// When clearing all languages (specificLanguage=null), also clears the event deduplication tracking.
        /// </remarks>
        public void ClearCache(string? specificLanguage = null)
        {
            if (specificLanguage != null)
            {
                _cache.ClearCache(specificLanguage);
                var keysToRemove = _imageCache.Keys
                    .Where(k => k.EndsWith($"_{specificLanguage}", StringComparison.Ordinal))
                    .ToList();
                foreach (var key in keysToRemove)
                {
                    _imageCache.TryRemove(key, out _);
                }
            }
            else
            {
                _cache.ClearCache();
                _imageCache.Clear();
                lock (_eventLock)
                {
                    _completedEvents.Clear();
                }
            }
        }

        /// <summary>
        /// Clears all cached images from memory and disk. Alias for <see cref="ClearCache()"/> with null parameter.
        /// </summary>
        public void ClearGeneralCache() => ClearCache();

        /// <summary>
        /// Releases all resources used by the <see cref="SharedImageService"/>.
        /// </summary>
        /// <remarks>
        /// Cancels all pending downloads, disposes the semaphore and cache, and optionally disposes the HTTP client
        /// if <c>disposeHttpClient</c> was set to true in the constructor. Clears the in-memory image cache.
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Cancel ongoing operations so awaiters wake up, but do NOT dispose the CTS
            // here — in-flight tasks may still touch _cts.Token. Once they observe
            // cancellation and finish, GC will collect both this object and the CTS.
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }

            try { _downloadSemaphore.Dispose(); } catch (ObjectDisposedException) { }
            if (_disposeHttpClient)
            {
                _httpClient.Dispose();
            }
            _cache.Dispose();
            _imageCache.Clear();
        }
    }

    /// <summary>
    /// Represents the response from Steam Store API's appdetails endpoint.
    /// </summary>
    internal class StoreApiResponse
    {
        /// <summary>
        /// Gets or sets whether the API request was successful.
        /// </summary>
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the app data returned by the API.
        /// </summary>
        [JsonPropertyName("data")]
        public StoreApiData? Data { get; set; }
    }

    /// <summary>
    /// Represents the data portion of a Steam Store API response.
    /// </summary>
    internal class StoreApiData
    {
        /// <summary>
        /// Gets or sets the URL to the game's header image.
        /// </summary>
        [JsonPropertyName("header_image")]
        public string? HeaderImage { get; set; }
    }
}
