using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;

namespace CommonUtilities
{
    /// <summary>
    /// Helper class providing common image loading logic with English fallback support.
    /// </summary>
    public static class ImageLoadingHelper
    {
        /// <summary>
        /// Loads an image with automatic English fallback for non-English languages.
        /// For non-English languages, displays English version first (if cached) while downloading target language.
        /// </summary>
        /// <param name="imageService">The image service to use.</param>
        /// <param name="appId">The game's AppID.</param>
        /// <param name="targetLanguage">The target language to load.</param>
        /// <param name="onEnglishFallbackLoaded">Callback when English fallback is loaded (optional).</param>
        /// <param name="currentLanguageGetter">Function to get current global language (for validation).</param>
        /// <returns>The final image path (target language or English) and its language, or (null, "") if there is no image.</returns>
        /// <remarks>
        /// Runs on the thread pool, because the cache and failure log checks read the disk and the apps
        /// call this from the UI thread. Both callbacks are therefore invoked on a thread pool thread.
        /// </remarks>
        public static Task<(string? imagePath, string loadedLanguage)> LoadWithEnglishFallbackAsync(
            SharedImageService imageService,
            int appId,
            string targetLanguage,
            Action<string>? onEnglishFallbackLoaded = null,
            Func<string>? currentLanguageGetter = null)
        {
            return Task.Run(() => LoadCoreAsync(imageService, appId, targetLanguage, onEnglishFallbackLoaded, currentLanguageGetter));
        }

        private static async Task<(string? imagePath, string loadedLanguage)> LoadCoreAsync(
            SharedImageService imageService,
            int appId,
            string targetLanguage,
            Action<string>? onEnglishFallbackLoaded,
            Func<string>? currentLanguageGetter)
        {
            bool isNonEnglish = !string.Equals(targetLanguage, "english", StringComparison.OrdinalIgnoreCase);
            bool englishCached = isNonEnglish && imageService.IsImageCached(appId, "english");

            // For non-English languages, load English fallback first if cached
            if (englishCached)
            {
                var englishPath = await imageService.GetGameImageAsync(appId, "english").ConfigureAwait(false);
                if (IsRealImage(englishPath))
                {
                    // Verify language hasn't changed (if validator provided)
                    if (currentLanguageGetter != null)
                    {
                        var globalLanguage = currentLanguageGetter();
                        if (!string.Equals(targetLanguage, globalLanguage, StringComparison.OrdinalIgnoreCase))
                        {
#if DEBUG
                            AppLogger.LogDebug($"Skipping English fallback for {appId} - language changed to {globalLanguage}");
#endif
                            return (null, "");
                        }
                    }

                    // Notify caller about English fallback (for immediate UI update)
                    try
                    {
                        onEnglishFallbackLoaded?.Invoke(englishPath);
                    }
#if DEBUG
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Error in English fallback callback for {appId}: {ex.GetType().Name}: {ex.Message}");
                        AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                    }
#else
                    catch
                    {
                        // A failing UI-update callback must not abort image loading.
                    }
#endif

#if DEBUG
                    AppLogger.LogDebug($"Loaded English fallback for {appId}, will attempt {targetLanguage} next");
#endif
                }
            }

            // Now load the target language image
            var targetPath = await imageService.GetGameImageAsync(appId, targetLanguage).ConfigureAwait(false);

            if (IsRealImage(targetPath))
            {
                var loadedLanguage = DetermineLanguageFromPath(targetPath, targetLanguage);
                return (targetPath, loadedLanguage);
            }

            // If target language failed but we had English fallback, return that
            if (englishCached)
            {
                var englishPath = await imageService.GetGameImageAsync(appId, "english").ConfigureAwait(false);
                if (IsRealImage(englishPath))
                {
                    return (englishPath, "english");
                }
            }

            return (null, "");
        }

        /// <summary>
        /// Checks for an existing image other than the placeholder, which the image service returns
        /// when nothing could be loaded.
        /// </summary>
        private static bool IsRealImage([NotNullWhen(true)] string? path) => !IsNoIcon(path) && File.Exists(path);

        /// <summary>
        /// Determines the language of an image from its file path.
        /// </summary>
        public static string DetermineLanguageFromPath(string imagePath, string requestedLanguage)
        {
            if (string.IsNullOrEmpty(imagePath))
                return requestedLanguage;

            var normalizedPath = imagePath.Replace('/', '\\');
            var parts = normalizedPath.Split('\\');

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (string.Equals(parts[i], "ImageCache", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < parts.Length)
                    {
                        return parts[i + 1].ToLowerInvariant();
                    }
                }
            }

            return requestedLanguage;
        }

        /// <summary>
        /// Checks if an image path corresponds to the specified language.
        /// </summary>
        public static bool IsPathFromLanguage(string? imagePath, string language)
        {
            if (string.IsNullOrEmpty(imagePath))
                return false;

            var normalizedPath = imagePath.Replace('/', '\\');
            return normalizedPath.Contains($"\\{language}\\", StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.Contains($"/{language}/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets the fallback image path (no_icon.png).
        /// </summary>
        public static string GetNoIconPath()
        {
            return Path.Combine(AppContext.BaseDirectory, "Assets", "no_icon.png");
        }

        /// <summary>
        /// Checks if an icon URI is the no_icon fallback.
        /// </summary>
        public static bool IsNoIcon(string? iconUri)
        {
            return string.IsNullOrEmpty(iconUri) ||
                   iconUri.Contains("no_icon.png", StringComparison.OrdinalIgnoreCase);
        }
    }
}
