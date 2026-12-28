using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CommonUtilities
{
    /// <summary>
    /// Shared image cache that downloads and stores images on disk with
    /// MIME validation, cache expiration, optional failure tracking, and
    /// per-domain/global throttling.
    /// </summary>
    public class GameImageCache : IDisposable
    {
        /// <summary>
        /// Represents the result of an image retrieval operation.
        /// </summary>
        /// <param name="Path">The absolute file path to the image, or empty string if retrieval failed.</param>
        /// <param name="Downloaded">True if the image was freshly downloaded from a CDN; false if loaded from cache or failed.</param>
        /// <param name="IsNotFound">True if the image was not found (404); false otherwise. Used to distinguish "image doesn't exist" from "CDN failure".</param>
        /// <param name="StatusCode">The HTTP status of a rejected download, or null if it succeeded or failed without an HTTP error status.</param>
        /// <param name="RetryAfter">How long the server asked to wait before the next request, if it did.</param>
        public readonly record struct ImageResult(string Path, bool Downloaded, bool IsNotFound = false, HttpStatusCode? StatusCode = null, TimeSpan? RetryAfter = null);

        private readonly string _baseCacheDir;
        private readonly HttpClient _http;
        private readonly bool _disposeHttpClient;
        private readonly SemaphoreSlim _concurrency;
        private readonly ConcurrentDictionary<string, Task<ImageResult>> _inFlight = new();
        private readonly TimeSpan _cacheDuration;
        private readonly ImageFailureTrackingService? _failureTracker;
        private readonly DomainRateLimiter _rateLimiter;

        private int _totalRequests;
        private int _completed;

        private static readonly Dictionary<string, string> MimeToExtension = new(StringComparer.OrdinalIgnoreCase)
        {
            ["image/jpeg"] = ".jpg",
            ["image/jpg"] = ".jpg",
            ["image/png"] = ".png",
            ["image/gif"] = ".gif",
            ["image/webp"] = ".webp",
            ["image/bmp"] = ".bmp",
            ["image/avif"] = ".avif",
            ["image/x-icon"] = ".ico",
            ["image/vnd.microsoft.icon"] = ".ico",
        };

        /// <summary>
        /// Initializes a new instance of the <see cref="GameImageCache"/> with configurable rate limiting,
        /// concurrency control, and optional failure tracking.
        /// </summary>
        /// <param name="baseCacheDir">The base directory where language-specific cache folders will be created (e.g., %LOCALAPPDATA%/AchievoLab/ImageCache).</param>
        /// <param name="failureTracker">Optional service to track download failures per language to prevent retry storms. Implements 7-day failure tracking.</param>
        /// <param name="maxConcurrency">Maximum number of concurrent downloads allowed across all domains (default: 4). This is the per-cache semaphore limit.</param>
        /// <param name="cacheDuration">Time-to-live for successfully cached images. Defaults to TimeSpan.MaxValue (never expire). Images are validated via MIME check on every access.</param>
        /// <param name="maxConcurrentRequestsPerDomain">Maximum concurrent requests allowed per domain to prevent overwhelming CDN servers (default: 2).</param>
        /// <param name="tokenBucketCapacity">Maximum token capacity for the rate limiter's token bucket (default: 15). Controls burst allowance.</param>
        /// <param name="fillRatePerSecond">Rate at which tokens are added to the bucket per second (default: 2). Lower values = stricter rate limiting.</param>
        /// <param name="initialTokens">Initial tokens in the bucket. Defaults to <paramref name="tokenBucketCapacity"/> (start with full bucket).</param>
        /// <param name="baseDomainDelay">Base delay between requests to the same domain. If null, only token bucket limits apply.</param>
        /// <param name="jitterSeconds">Random jitter added to delays to avoid thundering herd (default: 0.1s).</param>
        /// <param name="httpClient">Optional HttpClient instance. If null, uses <see cref="HttpClientProvider.Shared"/> singleton.</param>
        /// <param name="disposeHttpClient">If true and <paramref name="httpClient"/> is provided, the HttpClient will be disposed with this cache instance.</param>
        public GameImageCache(string baseCacheDir,
            ImageFailureTrackingService? failureTracker = null,
            int maxConcurrency = 4,
            TimeSpan? cacheDuration = null,
            int maxConcurrentRequestsPerDomain = 2,
            int tokenBucketCapacity = 15,
            double fillRatePerSecond = 2,
            double? initialTokens = null,
            TimeSpan? baseDomainDelay = null,
            double jitterSeconds = 0.1,
            HttpClient? httpClient = null,
            bool disposeHttpClient = false)
        {
            _baseCacheDir = baseCacheDir;
            Directory.CreateDirectory(_baseCacheDir);
            _failureTracker = failureTracker;
            _concurrency = new SemaphoreSlim(maxConcurrency);
            // CHANGED: Successfully downloaded images never expire (was 30 days)
            _cacheDuration = cacheDuration ?? TimeSpan.MaxValue;

            _rateLimiter = new DomainRateLimiter(maxConcurrentRequestsPerDomain, tokenBucketCapacity, fillRatePerSecond, initialTokens ?? tokenBucketCapacity, baseDomainDelay, jitterSeconds);
            _http = httpClient ?? HttpClientProvider.Shared;
            _disposeHttpClient = disposeHttpClient && httpClient != null;
        }

        /// <summary>
        /// Gets the language-specific cache directory, creating it if it doesn't exist.
        /// Cache isolation by language prevents cross-contamination of localized images.
        /// </summary>
        /// <param name="language">The language code (e.g., "english", "tchinese", "japanese").</param>
        /// <returns>The absolute path to the language-specific cache directory.</returns>
        private string GetCacheDir(string language)
        {
            var dir = Path.Combine(_baseCacheDir, language);
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// Turns a cache key into a file name. Achievement names are free text chosen by the game's
        /// developer, so a key can contain path separators and other characters Windows rejects.
        /// </summary>
        /// <remarks>
        /// Valid keys are returned unchanged so existing cache files still match. The hash keeps keys
        /// apart that only differ in the replaced characters.
        /// </remarks>
        private static string GetSafeFileName(string cacheKey)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            if (cacheKey.IndexOfAny(invalidChars) < 0)
            {
                return cacheKey;
            }

            var sanitized = string.Join("_", cacheKey.Split(invalidChars));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey));
            return $"{sanitized}_{Convert.ToHexString(hash, 0, 4)}";
        }

        /// <summary>
        /// Raised whenever download progress changes. Parameters are the number
        /// of completed downloads and total initiated downloads.
        /// </summary>
        public event Action<int, int>? ProgressChanged;

        /// <summary>
        /// Resets the download progress counters to zero and triggers a <see cref="ProgressChanged"/> event.
        /// Useful when starting a new batch of downloads (e.g., after language switch) to reset UI progress indicators.
        /// </summary>
        public void ResetProgress()
        {
            Interlocked.Exchange(ref _totalRequests, 0);
            Interlocked.Exchange(ref _completed, 0);
            ReportProgress();
        }

        /// <summary>
        /// Gets the current download progress counters in a thread-safe manner.
        /// </summary>
        /// <returns>A tuple containing (completed downloads, total initiated downloads).</returns>
        public (int completed, int total) GetProgress()
        {
            var total = Volatile.Read(ref _totalRequests);
            var completed = Volatile.Read(ref _completed);
            return (completed, total);
        }

        /// <summary>
        /// Attempts to retrieve a cached image path synchronously without downloading.
        /// Checks all supported image extensions and validates cache freshness via MIME validation.
        /// </summary>
        /// <param name="cacheKey">The cache key, typically the Steam AppID (e.g., "480").</param>
        /// <param name="language">The target language for the image (default: "english").</param>
        /// <param name="checkEnglishFallback">If true and target language is not English, also checks English cache as fallback (default: true).</param>
        /// <returns>The absolute path to the cached image if found and valid, otherwise null.</returns>
        /// <remarks>
        /// This method is optimized for instant display during language switches. It enables the smart fallback strategy
        /// where English images display immediately while target language downloads in background.
        /// </remarks>
        public string? TryGetCachedPath(string cacheKey, string language = "english", bool checkEnglishFallback = true)
        {
            string? Check(string basePath)
            {
                foreach (var candidateExt in new HashSet<string>(MimeToExtension.Values))
                {
                    var path = basePath + candidateExt;
                    if (File.Exists(path))
                    {
                        if (IsCacheValid(path))
                        {
                            return path;
                        }
                    }
                }
                return null;
            }

            var dir = GetCacheDir(language);
            var basePath = Path.Combine(dir, GetSafeFileName(cacheKey));
            var result = Check(basePath);
            if (result != null)
            {
                return result;
            }

            if (checkEnglishFallback && !string.Equals(language, "english", StringComparison.OrdinalIgnoreCase))
            {
                var englishBase = Path.Combine(GetCacheDir("english"), GetSafeFileName(cacheKey));
                return Check(englishBase);
            }

            return null;
        }

        /// <summary>
        /// Attempts to retrieve a cached image URI synchronously without downloading.
        /// This is a convenience wrapper around <see cref="TryGetCachedPath"/> that returns a file:// URI.
        /// </summary>
        /// <param name="cacheKey">The cache key, typically the Steam AppID (e.g., "480").</param>
        /// <param name="language">The target language for the image (default: "english").</param>
        /// <param name="checkEnglishFallback">If true and target language is not English, also checks English cache as fallback (default: true).</param>
        /// <returns>A file:// URI to the cached image if found and valid, otherwise null.</returns>
        public Uri? TryGetCachedUri(string cacheKey, string language = "english", bool checkEnglishFallback = true)
        {
            var path = TryGetCachedPath(cacheKey, language, checkEnglishFallback);
            if (path != null && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                return uri;
            }
            return null;
        }

        /// <summary>
        /// Gets the image path asynchronously, downloading from the specified URI if not cached.
        /// This is the core single-URL retrieval method with deduplication, failure tracking, and rate limiting.
        /// </summary>
        /// <param name="cacheKey">The cache key, typically the Steam AppID (e.g., "480").</param>
        /// <param name="uri">The CDN URL to download from if not cached.</param>
        /// <param name="language">The target language for the image (default: "english").</param>
        /// <param name="failureId">Optional AppID for failure tracking. If provided and download fails, this ID will be tracked to prevent retry storms for 7 days.</param>
        /// <param name="cancellationToken">Cancellation token to abort the download operation.</param>
        /// <param name="checkEnglishFallback">If true and target language is not English, checks English cache before downloading (default: true).</param>
        /// <returns>An <see cref="ImageResult"/> containing the image path and whether it was downloaded. Empty path indicates failure.</returns>
        /// <remarks>
        /// In-flight deduplication ensures multiple concurrent requests for the same image share a single download task.
        /// If the image is already cached and valid, it returns immediately with Downloaded=false.
        /// If failure tracking indicates recent failures for this ID+language, returns empty path without attempting download.
        /// A caller that tries several URLs for one image must leave <paramref name="failureId"/> out and track the failure
        /// itself, or the first failed URL makes the remaining ones be skipped.
        /// </remarks>
        public Task<ImageResult> GetImagePathAsync(string cacheKey, Uri uri, string language = "english", int? failureId = null, CancellationToken cancellationToken = default, bool checkEnglishFallback = true)
        {
            var cacheDir = GetCacheDir(language);
            var basePath = Path.Combine(cacheDir, GetSafeFileName(cacheKey));

            if (_inFlight.TryGetValue(basePath, out var existing))
            {
                return existing;
            }

            var cached = TryGetCachedPath(cacheKey, language, checkEnglishFallback);
            if (cached != null)
            {
                Interlocked.Increment(ref _totalRequests);
                Interlocked.Increment(ref _completed);
                ReportProgress();
                if (failureId.HasValue)
                {
                    _failureTracker?.RemoveFailedRecord(failureId.Value, language);
                }
                return Task.FromResult(new ImageResult(cached, false));
            }

            if (failureId.HasValue && _failureTracker?.ShouldSkipDownload(failureId.Value, language) == true)
            {
                Interlocked.Increment(ref _totalRequests);
                Interlocked.Increment(ref _completed);
                ReportProgress();
                return Task.FromResult(new ImageResult(string.Empty, false));
            }

            var ext = Path.GetExtension(uri.AbsolutePath);
            if (string.IsNullOrEmpty(ext))
            {
                ext = ".jpg";
            }

            // Register the placeholder in _inFlight BEFORE starting any work, so the removal in the
            // finally below always has an entry to remove no matter how fast the download completes.
            //
            // The download must NOT be started via Task.Run(delegate, cancellationToken): when the
            // token is already cancelled that overload never invokes the delegate, so the finally
            // never runs and the key stays in _inFlight forever, poisoning this image for the rest
            // of the process. Cancellation is handled inside DownloadAsync instead.
            var tcs = new TaskCompletionSource<ImageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlight = _inFlight.GetOrAdd(basePath, tcs.Task);
            if (!ReferenceEquals(inFlight, tcs.Task))
            {
                // Another caller registered first; share its result.
                return inFlight;
            }

            Interlocked.Increment(ref _totalRequests);
            ReportProgress();

            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await DownloadAsync(cacheKey, language, uri, basePath, ext, failureId, cancellationToken).ConfigureAwait(false);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    // Remove only our own entry — a later request may already have registered a new one.
                    _inFlight.TryRemove(new KeyValuePair<string, Task<ImageResult>>(basePath, tcs.Task));
                    Interlocked.Increment(ref _completed);
                    ReportProgress();
                }
            });

            return tcs.Task;
        }

        /// <summary>
        /// Downloads an image from a CDN with rate limiting, MIME validation, and comprehensive error handling.
        /// This is the low-level download worker that handles the actual HTTP request and file caching.
        /// </summary>
        /// <param name="cacheKey">The cache key, typically the Steam AppID.</param>
        /// <param name="language">The target language for the image.</param>
        /// <param name="uri">The CDN URL to download from.</param>
        /// <param name="basePath">The base file path for caching (without extension).</param>
        /// <param name="ext">The initial file extension guess (will be replaced based on Content-Type header).</param>
        /// <param name="failureId">Optional AppID for failure tracking.</param>
        /// <param name="cancellationToken">Cancellation token to abort the download operation.</param>
        /// <returns>An <see cref="ImageResult"/> containing the downloaded image path or empty string on failure.</returns>
        /// <remarks>
        /// Download pipeline:
        /// 1. Waits for concurrency semaphore slot (max 4 concurrent downloads by default)
        /// 2. Waits for domain rate limiter token (prevents CDN throttling)
        /// 3. Sends HTTP GET with image Accept headers
        /// 4. Handles 429 Too Many Requests and 403 Forbidden with Retry-After parsing
        /// 5. Validates Content-Type and maps to correct file extension via MimeToExtension
        /// 6. Writes response stream to a temporary file
        /// 7. Validates it with MIME magic number check and moves it into place (prevents corrupted cache)
        /// 8. Updates failure tracker on success/failure
        /// 9. Handles ObjectDisposedException gracefully during app shutdown or language switch
        /// 10. Distinguishes 404 Not Found (expected for localized images) from other errors
        /// 11. Updates progress counters and reports to subscribers
        /// </remarks>
        private async Task<ImageResult> DownloadAsync(string cacheKey, string language, Uri uri, string basePath, string ext, int? failureId, CancellationToken cancellationToken)
        {
            try
            {
                await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // CRITICAL: Semaphore was disposed during language switch or app shutdown
                // This happens when downloads are in-flight and semaphore gets disposed
                AppLogger.LogDebug($"Concurrency semaphore disposed while waiting for {uri}, aborting download");
                return new ImageResult(string.Empty, false);
            }
            catch (OperationCanceledException ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    AppLogger.LogDebug($"Unexpected cancellation for {uri}: {ex.Message}");
                    if (failureId.HasValue)
                    {
                        _failureTracker?.RecordFailedDownload(failureId.Value, language);
                    }
                }
                return new ImageResult(string.Empty, false);
            }

            try
            {
                bool success = false;
                TimeSpan? retryDelay = null;
                bool rateLimiterAcquired = false;
                bool abandoned = false;
                try
                {
                    await _rateLimiter.WaitAsync(uri, cancellationToken).ConfigureAwait(false);
                    rateLimiterAcquired = true;
                    AppLogger.LogDebug($"Starting image download for {uri}");
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.Add("Accept", "image/webp,image/avif,image/apng,image/svg+xml,image/*,*/*;q=0.8");
                    using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        retryDelay = ParseRetryAfter(response);
                        throw new HttpRequestException($"Failed: {response.StatusCode}", null, response.StatusCode);
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"Failed: {response.StatusCode}", null, response.StatusCode);
                    }

                    var mime = response.Content.Headers.ContentType?.MediaType;
                    if (!string.IsNullOrEmpty(mime) && MimeToExtension.TryGetValue(mime, out var mapped))
                    {
                        ext = mapped;
                    }

                    var path = basePath + ext;

                    // Never write to the final path directly: cached images are kept forever, so a
                    // crash halfway through would leave a broken one behind for good.
                    var tempPath = $"{basePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        await using (var fs = File.Create(tempPath))
                        {
                            await response.Content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
                        }

                        // Re-open and check what was just written. Only discard it when the bytes were
                        // read and are not an image — an Unreadable result here means the file is
                        // momentarily locked (an antivirus scan, say), not that the download is bad.
                        var outcome = ImageValidation.Validate(tempPath);
                        if (outcome == ImageValidationOutcome.Invalid)
                        {
                            throw new InvalidDataException("Invalid image file");
                        }

                        if (outcome == ImageValidationOutcome.Unreadable)
                        {
                            AppLogger.LogDebug($"Downloaded image '{tempPath}' could not be re-read for validation; keeping it.");
                        }

                        await MoveIntoCacheAsync(tempPath, path, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Already gone after a successful move
                        try { File.Delete(tempPath); } catch { }
                    }

                    if (failureId.HasValue)
                    {
                        _failureTracker?.RemoveFailedRecord(failureId.Value, language);
                    }
                    success = true;
                    return new ImageResult(path, true);
                }
                catch (HttpRequestException ex)
                {
                    // Check if it's a 404 - this is expected for many localized images
                    bool isNotFound = ex.StatusCode == System.Net.HttpStatusCode.NotFound;

                    if (isNotFound)
                    {
                        AppLogger.LogDebug($"Image not found at {uri} (404) - will try fallback");
                        // Don't record 404 as a failure for tracking purposes
                        success = true;
                        return new ImageResult(string.Empty, false, IsNotFound: true);
                    }
                    else
                    {
                        AppLogger.LogDebug($"HTTP request failed for {uri}: {ex.StatusCode} - {ex.Message}");
                        if (failureId.HasValue)
                        {
                            _failureTracker?.RecordFailedDownload(failureId.Value, language);
                        }
                        return new ImageResult(string.Empty, false, StatusCode: ex.StatusCode, RetryAfter: retryDelay);
                    }
                }
                catch (TaskCanceledException ex)
                {
                    abandoned = cancellationToken.IsCancellationRequested;
                    if (!abandoned)
                    {
                        AppLogger.LogDebug($"Request timeout for {uri}: {ex.Message}");
                        if (failureId.HasValue)
                        {
                            _failureTracker?.RecordFailedDownload(failureId.Value, language);
                        }
                    }
                    return new ImageResult(string.Empty, false);
                }
                catch (OperationCanceledException ex)
                {
                    abandoned = cancellationToken.IsCancellationRequested;
                    if (!abandoned)
                    {
                        AppLogger.LogDebug($"Unexpected cancellation for {uri}: {ex.Message}");
                        if (failureId.HasValue)
                        {
                            _failureTracker?.RecordFailedDownload(failureId.Value, language);
                        }
                    }
                    return new ImageResult(string.Empty, false);
                }
                catch (ObjectDisposedException ex)
                {
                    // CRITICAL: Semaphore (concurrency or rate limiter) was disposed during download
                    // This happens during language switch or app shutdown
                    abandoned = true;
                    AppLogger.LogDebug($"Semaphore disposed during download for {uri}: {ex.Message}");
                    return new ImageResult(string.Empty, false);
                }
                catch (Exception ex)
                {
                    AppLogger.LogDebug($"Unexpected error downloading {uri}: {ex.GetType().Name} - {ex.Message}");
                    if (failureId.HasValue)
                    {
                        _failureTracker?.RecordFailedDownload(failureId.Value, language);
                    }
                    return new ImageResult(string.Empty, false);
                }
                finally
                {
                    if (rateLimiterAcquired)
                    {
                        try
                        {
                            if (abandoned)
                            {
                                // Stopped by us, not by the server: must not slow down the next request
                                _rateLimiter.ReleaseWithoutOutcome(uri);
                            }
                            else
                            {
                                _rateLimiter.RecordCall(uri, success, retryDelay);
                            }
                        }
                        catch (Exception ex)
                        {
                            // CRITICAL: Catch exceptions from RecordCall (especially ObjectDisposedException during language switch)
                            // If semaphore.Release() throws in RecordCall, this prevents crash
                            AppLogger.LogDebug($"Error in RecordCall for {uri}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    _concurrency.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Semaphore was disposed (app shutting down or language switch), ignore
                    AppLogger.LogDebug($"Semaphore already disposed for {uri}, skipping release");
                }
                // Note: _inFlight cleanup, _completed increment, and ReportProgress() are now handled
                // in the wrapper task in GetImagePathAsync to avoid a race condition
            }
        }

        /// <summary>
        /// Moves a finished download to its cache path.
        /// </summary>
        /// <remarks>
        /// AnSAM and MyOwnGames share the cache folder, so the other process may be reading or writing
        /// the same image right now, which makes the move fail. The image it wrote is as good as ours.
        /// </remarks>
        private static async Task MoveIntoCacheAsync(string tempPath, string path, CancellationToken cancellationToken)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (ImageValidation.Validate(path) != ImageValidationOutcome.Invalid)
                    {
                        AppLogger.LogDebug($"Could not replace '{path}' ({ex.Message}); using the image already there.");
                        return;
                    }

                    if (attempt == maxAttempts)
                    {
                        throw;
                    }
                }

                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Clears cached images from disk for a specific language or all languages.
        /// Used when user wants to force re-download of images or free up disk space.
        /// </summary>
        /// <param name="language">The language to clear cache for, or null to clear all language caches. Defaults to null (clear all).</param>
        /// <remarks>
        /// If <paramref name="language"/> is null or empty, the entire base cache directory is deleted and recreated.
        /// If <paramref name="language"/> is specified, only that language's subdirectory is deleted.
        /// Exceptions are logged but not thrown to prevent cache clearing failures from crashing the app.
        /// </remarks>
        public void ClearCache(string? language = null)
        {
            try
            {
                if (string.IsNullOrEmpty(language))
                {
                    if (Directory.Exists(_baseCacheDir))
                    {
                        Directory.Delete(_baseCacheDir, true);
                        Directory.CreateDirectory(_baseCacheDir);
                    }
                }
                else
                {
                    var dir = GetCacheDir(language);
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, true);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Failed to clear cache for language '{language ?? "all"}': {ex.GetType().Name} - {ex.Message}");
            }
        }

        /// <summary>
        /// Validates that a cached image file is still valid and usable.
        /// Performs MIME magic number validation and TTL check to prevent corrupted or stale cache usage.
        /// </summary>
        /// <param name="path">The absolute path to the cached image file.</param>
        /// <returns>True if the file is not known to be broken and hasn't exceeded the cache duration TTL, otherwise false.</returns>
        /// <remarks>
        /// Validation checks performed:
        /// 1. MIME magic number validation via <see cref="ImageValidation.Validate"/> (reads first few bytes to confirm it's a real image)
        /// 2. Cache duration check - compares file's LastWriteTimeUtc against <see cref="_cacheDuration"/>
        ///
        /// As of current implementation, _cacheDuration defaults to TimeSpan.MaxValue, so successfully downloaded images never expire.
        /// This validation still runs to catch corrupted files and provides future flexibility for expiration policies.
        /// </remarks>
        private bool IsCacheValid(string path)
        {
            try
            {
                // A file that is locked right now is still cached; treating it as missing would
                // download it again over the lock.
                if (ImageValidation.Validate(path) == ImageValidationOutcome.Invalid)
                {
                    return false;
                }

                var info = new FileInfo(path);
                if (DateTime.UtcNow - info.LastWriteTimeUtc > _cacheDuration)
                {
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Failed to validate cache for '{path}': {ex.GetType().Name} - {ex.Message}");
            }
            return false;
        }

        /// <summary>
        /// Parses the Retry-After HTTP header from a 429 Too Many Requests or 403 Forbidden response.
        /// Used to respect server-imposed back-off delays.
        /// </summary>
        /// <param name="response">The HTTP response message containing the Retry-After header.</param>
        /// <returns>
        /// A TimeSpan indicating how long to wait before retrying, or null if the header is missing or invalid.
        /// Supports both delta-seconds format (e.g., "120") and HTTP-date format (e.g., "Wed, 21 Oct 2015 07:28:00 GMT").
        /// </returns>
        internal static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
        {
            var retry = response.Headers.RetryAfter;
            if (retry != null)
            {
                if (retry.Delta.HasValue)
                    return retry.Delta;
                if (retry.Date.HasValue)
                {
                    var delay = retry.Date.Value - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero)
                        return delay;
                }
            }
            return null;
        }

        /// <summary>
        /// Notifies all <see cref="ProgressChanged"/> subscribers with current download progress.
        /// Safely invokes each handler in the invocation list with exception isolation.
        /// </summary>
        /// <remarks>
        /// This method is called after every progress counter update (total incremented, completed incremented).
        /// Each handler is invoked individually with try-catch to prevent one failing subscriber from affecting others.
        /// Uses volatile reads to ensure thread-safe access to counters.
        /// </remarks>
        private void ReportProgress()
        {
            var total = Volatile.Read(ref _totalRequests);
            var completed = Volatile.Read(ref _completed);
            var handlers = ProgressChanged;
            if (handlers == null)
                return;
            foreach (Action<int, int> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(completed, total);
                }
                catch { }
            }
        }

        /// <summary>
        /// Checks if we should skip downloading for a specific App ID and language due to recent failures
        /// </summary>
        public bool ShouldSkipDownload(int appId, string language) => _failureTracker?.ShouldSkipDownload(appId, language) ?? false;

        /// <summary>
        /// Records a failed download attempt for specific language
        /// </summary>
        public void RecordFailedDownload(int appId, string language) => _failureTracker?.RecordFailedDownload(appId, language);

        /// <summary>
        /// Removes a failed download record for specific language (called when download succeeds)
        /// </summary>
        public void RemoveFailedRecord(int appId, string language) => _failureTracker?.RemoveFailedRecord(appId, language);

        public void Dispose()
        {
            if (_disposeHttpClient)
            {
                _http.Dispose();
            }
            _concurrency?.Dispose();
            _rateLimiter.Dispose();
        }
    }
}
