using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommonUtilities;

namespace MyOwnGames
{
    /// <summary>What <see cref="GameEntry.ShowCachedCover"/> left to load.</summary>
    public enum CoverNeed
    {
        /// <summary>The cover is in the requested language.</summary>
        None,

        /// <summary>There is no cover yet.</summary>
        Missing,

        /// <summary>An English cover is shown in place of the requested language.</summary>
        Upgrade
    }

    /// <summary>
    /// A game tile in the main window.
    /// </summary>
    public class GameEntry : INotifyPropertyChanged, IImageLoadableItem
    {
        private const string English = "english";

        public int AppId { get; set; }

        private string _iconUri = "";
        private volatile bool _isUpdatingIcon = false;

        private volatile bool _coverLoading = false;
        private string _loadedLanguage = "";

        public string IconUri
        {
            get => _iconUri;
            set
            {
                if (_isUpdatingIcon) return;

                try
                {
                    _isUpdatingIcon = true;

                    if (_iconUri != value || !string.IsNullOrEmpty(value))
                    {
                        _iconUri = value;
                        OnPropertyChanged();
                    }
                }
                finally
                {
                    _isUpdatingIcon = false;
                }
            }
        }

        private string _nameEn = "";
        public string NameEn
        {
            get => _nameEn;
            set
            {
                if (_nameEn != value)
                {
                    _nameEn = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayName));
                }
            }
        }

        public Dictionary<string, string> LocalizedNames { get; set; } = new();

        private string _currentLanguage = English;
        public string CurrentLanguage
        {
            get => _currentLanguage;
            set
            {
                if (_currentLanguage != value)
                {
                    _currentLanguage = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayName));
                }
            }
        }

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(CurrentLanguage) &&
                    LocalizedNames.TryGetValue(CurrentLanguage, out var localizedName) &&
                    !string.IsNullOrEmpty(localizedName))
                {
                    return localizedName;
                }

                return NameEn;
            }
        }

        public string NameLocalized
        {
            get => DisplayName;
            set
            {
                if (!string.IsNullOrEmpty(CurrentLanguage) && !string.IsNullOrEmpty(value))
                {
                    LocalizedNames[CurrentLanguage] = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayName));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            try
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in GameEntry.OnPropertyChanged: {ex.Message}");
            }
        }

        public void SetLocalizedName(string language, string name)
        {
            LocalizedNames[language] = name;
            if (language == CurrentLanguage)
            {
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(NameLocalized));
            }
        }

        /// <summary>
        /// Checks whether the keyword search shows this game. An empty keyword shows every game.
        /// </summary>
        public bool MatchesKeyword(string? keyword)
        {
            return string.IsNullOrWhiteSpace(keyword)
                || NameLocalized.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || NameEn.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || AppId.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Shows a cover if it is right for the current language: either in that language, or in
        /// English while nothing better is shown. Call on the UI thread.
        /// </summary>
        /// <remarks>
        /// Covers arrive from several places and in any order, so one for a language that has been
        /// left, or an English one that comes in late, must not replace what is on screen.
        /// </remarks>
        /// <returns>True if the cover is now shown.</returns>
        public bool TrySetCover(string? imagePath, string coverLanguage)
        {
            if (string.IsNullOrEmpty(imagePath) || ImageLoadingHelper.IsNoIcon(imagePath))
                return false;

            if (!IsSameLanguage(coverLanguage, CurrentLanguage) &&
                (!IsSameLanguage(coverLanguage, English) || IsCoverFromLanguage(CurrentLanguage)))
            {
                return false;
            }

            _loadedLanguage = coverLanguage;
            var uri = new Uri(imagePath).AbsoluteUri;
            if (_iconUri != uri)
            {
                IconUri = uri;
            }
            return true;
        }

        /// <summary>
        /// Shows the best cover on disk for the current language and tells what is left to load.
        /// Call on the UI thread.
        /// </summary>
        /// <param name="findCachedPath">Returns the path of the cached cover of an app in a language, or null.</param>
        public CoverNeed ShowCachedCover(Func<int, string, string?> findCachedPath)
        {
            if (IsCoverFromLanguage(CurrentLanguage) ||
                TrySetCover(findCachedPath(AppId, CurrentLanguage), CurrentLanguage))
            {
                return CoverNeed.None;
            }

            if (ImageLoadingHelper.IsNoIcon(IconUri) && !IsSameLanguage(CurrentLanguage, English))
            {
                TrySetCover(findCachedPath(AppId, English), English);
            }

            return ImageLoadingHelper.IsNoIcon(IconUri) ? CoverNeed.Missing : CoverNeed.Upgrade;
        }

        public async Task LoadCoverAsync(SharedImageService imageService, string? languageOverride = null, bool forceReload = false)
        {
            if (_coverLoading)
            {
#if DEBUG
                AppLogger.LogDebug($"Skipping LoadCoverAsync for {AppId}: already loading");
#endif
                return;
            }

            if (!forceReload && !ImageLoadingHelper.IsNoIcon(IconUri))
            {
#if DEBUG
                AppLogger.LogDebug($"Skipping LoadCoverAsync for {AppId}: already has valid image");
#endif
                return;
            }

            _coverLoading = true;

            string language = languageOverride ?? CurrentLanguage;

#if DEBUG
            AppLogger.LogDebug($"LoadCoverAsync started for {AppId}, language={language}");
#endif

            try
            {
                var (imagePath, loadedLanguage) = await ImageLoadingHelper.LoadWithEnglishFallbackAsync(
                    imageService,
                    AppId,
                    language,
                    onEnglishFallbackLoaded: englishPath => Dispatcher.UIThread.Post(() => TrySetCover(englishPath, English)),
                    currentLanguageGetter: () => CurrentLanguage);

                Dispatcher.UIThread.Post(() => TrySetCover(imagePath, loadedLanguage));
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error loading cover for {AppId}: {ex.Message}");
            }
            finally
            {
                _coverLoading = false;
            }
        }

        public void ClearLoadingState()
        {
            _coverLoading = false;
            _loadedLanguage = "";
        }

        public bool IsCoverFromLanguage(string language) =>
            !ImageLoadingHelper.IsNoIcon(IconUri) && IsSameLanguage(_loadedLanguage, language);

        private static bool IsSameLanguage(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
