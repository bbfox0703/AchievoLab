using AnSAM.Services;
using AnSAM.Steam;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommonUtilities;

namespace AnSAM
{
    public partial class MainWindow : Window
    {
        public ObservableCollection<GameItem> Games { get; } = new();
        private readonly List<GameItem> _allGames = new();
        private readonly SteamClient _steamClient;
        private readonly SharedImageService _imageService;
        private string _currentLanguage = "english";
        private readonly LanguageSwitchQueue _languageSwitches = new();
        private CancellationTokenSource _sequentialLoadCts = new();

        private enum ProgressContext
        {
            None = 0,
            InitialLoad = 1,
            LanguageSwitch = 2,
            CacheCheck = 3
        }
        private ProgressContext _currentProgressContext = ProgressContext.None;
        private readonly object _progressLock = new object();

        private bool _autoLoaded;
        private bool _languageInitialized;
        // Nullable because the parameterless designer constructor never creates it.
        private readonly DispatcherTimer? _cdnStatsTimer;
        private DispatcherTimer? _searchDebounceTimer;
        private readonly ThemeManagementService _themeService = new();
        private readonly ApplicationSettingsService _settingsService = new();

        public MainWindow()
        {
            InitializeComponent();
            _steamClient = new SteamClient();
            _imageService = new SharedImageService(HttpClientProvider.Shared);
            DataContext = this;
        }

        public MainWindow(SteamClient steamClient, ThemeVariant theme)
        {
            _steamClient = steamClient;
            _imageService = new SharedImageService(HttpClientProvider.Shared);
            InitializeComponent();
            DataContext = this;

            // Restore last position/size/maximized state and keep it remembered.
            WindowPlacementManager.Attach(this, "AnSAM", _settingsService);

            InitializeLanguageComboBox();

            // Set window icon
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AnSAM.ico");
            if (File.Exists(iconPath))
            {
                Icon = new WindowIcon(iconPath);
            }

            ApplyTheme(theme, save: false);
            KeyDown += OnWindowKeyDown;

            if (!_steamClient.Initialized)
            {
                StatusText.Text = "Steam unavailable";
            }
            GameListService.StatusChanged += OnGameListStatusChanged;
            GameListService.ProgressChanged += OnGameListProgressChanged;
            Opened += OnWindowOpened;
            Closed += OnWindowClosed;

            GameLauncher.Initialize();

            _cdnStatsTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _cdnStatsTimer.Tick += CdnStatsTimer_Tick;
            _cdnStatsTimer.Start();

            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;

            // Subscribe to AutoCompleteBox text changes in code (event signature differs from XAML binding)
            SearchBox.TextChanged += SearchBox_TextChanged;
        }

        private void InitializeLanguageComboBox()
        {
            var languages = SteamLanguageResolver.SupportedLanguages;

            var osLanguage = SteamLanguageResolver.GetSteamLanguage();
            if (!languages.Contains(osLanguage, StringComparer.OrdinalIgnoreCase))
            {
                osLanguage = "english";
            }

            var ordered = languages.Where(l => !string.Equals(l, osLanguage, StringComparison.OrdinalIgnoreCase) &&
                                               !string.Equals(l, "english", StringComparison.OrdinalIgnoreCase))
                                   .OrderBy(l => l)
                                   .ToList();

            ordered.Insert(0, "english");
            if (!string.Equals(osLanguage, "english", StringComparison.OrdinalIgnoreCase))
            {
                ordered.Insert(0, osLanguage);
            }

            foreach (var lang in ordered)
            {
                LanguageComboBox.Items.Add(lang);
            }

            // Restore the saved preference. LanguageComboBox_SelectionChanged has always written
            // "Language" to the shared settings.json, but the value read back here was discarded
            // and startup hard-coded english, so the setting never had any effect.
            _settingsService.TryGetString("Language", out var saved);
            string initial = !string.IsNullOrWhiteSpace(saved) &&
                             languages.Contains(saved, StringComparer.OrdinalIgnoreCase)
                ? ordered.First(l => string.Equals(l, saved, StringComparison.OrdinalIgnoreCase))
                : "english";

            LanguageComboBox.SelectedItem = initial;
            SteamLanguageResolver.OverrideLanguage = initial;
            _ = _imageService.SetLanguage(initial);
            _currentLanguage = initial;
            _languageInitialized = true;
        }

        private void ApplyTheme(ThemeVariant theme, bool save = true)
        {
            _themeService.ApplyTheme(theme);

            StatusText.Text = theme == ThemeVariant.Default ? "Theme: System default"
                : theme == ThemeVariant.Light ? "Theme: Light"
                : theme == ThemeVariant.Dark ? "Theme: Dark"
                : "Theme: ?";

            if (save)
            {
                var themeStr = theme == ThemeVariant.Dark ? "Dark"
                    : theme == ThemeVariant.Light ? "Light"
                    : "Default";
                _settingsService.TrySetString("AppTheme", themeStr);
            }
        }

        private void Theme_Default_Click(object? sender, RoutedEventArgs e) => ApplyTheme(ThemeVariant.Default);
        private void Theme_Light_Click(object? sender, RoutedEventArgs e) => ApplyTheme(ThemeVariant.Light);
        private void Theme_Dark_Click(object? sender, RoutedEventArgs e) => ApplyTheme(ThemeVariant.Dark);

        private async void LaunchByAppId_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var inputBox = new TextBox
                {
                    PlaceholderText = "Enter Steam App ID (e.g., 730 for CS:GO)"
                };

                var dialog = new Window
                {
                    Title = "Launch by App ID",
                    Width = 400,
                    Height = 160,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(16),
                        Spacing = 12,
                        Children =
                        {
                            inputBox,
                            new StackPanel
                            {
                                Orientation = Avalonia.Layout.Orientation.Horizontal,
                                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                                Spacing = 8,
                                Children =
                                {
                                    new Button { Content = "Launch", Name = "OkButton" },
                                    new Button { Content = "Cancel", Name = "CancelButton" }
                                }
                            }
                        }
                    }
                };

                var tcs = new TaskCompletionSource<string?>();
                dialog.Opened += (_, _) =>
                {
                    var panel = (StackPanel)dialog.Content!;
                    var buttonPanel = (StackPanel)panel.Children[1];
                    ((Button)buttonPanel.Children[0]).Click += (_, _) =>
                    {
                        tcs.TrySetResult(inputBox.Text);
                        dialog.Close();
                    };
                    ((Button)buttonPanel.Children[1]).Click += (_, _) =>
                    {
                        tcs.TrySetResult(null);
                        dialog.Close();
                    };
                };
                dialog.Closed += (_, _) => tcs.TrySetResult(null);

                await dialog.ShowDialog(this);
                var input = await tcs.Task;

                if (string.IsNullOrEmpty(input?.Trim()))
                {
                    StatusText.Text = "No App ID entered";
                    return;
                }

                if (!AppIdLaunch.TryParseAppId(input, out var appId))
                {
                    StatusText.Text = "Invalid App ID format";
                    return;
                }

                var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AchievoLab");
                StatusText.Text = $"Checking App ID {appId}...";
                var saved = await Task.Run(() => GameCacheService.TryAddUserGame(baseDir, _steamClient, appId));

                var launched = StartAchievementManager(new GameItem($"App {appId}", appId));
                StatusText.Text = AppIdLaunch.DescribeResult(
                    appId, launched ? null : DescribeManagerFailure(), saved, _steamClient.Initialized);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"LaunchByAppId_Click error: {ex}");
                StatusText.Text = "Failed to launch by App ID";
            }
        }

        private async void LanguageComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (!_languageInitialized)
                return;

            try
            {
                await _languageSwitches.RunAsync(
                    () => LanguageComboBox.SelectedItem as string,
                    () => _currentLanguage,
                    SwitchLanguageAsync);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"LanguageComboBox_SelectionChanged unexpected error: {ex}");
            }
        }

        private async Task SwitchLanguageAsync(string lang)
        {
            AppLogger.LogDebug($"Language changed from {_currentLanguage} to {lang}");

            try
            {
                SteamLanguageResolver.OverrideLanguage = lang;
                await _imageService.SetLanguage(lang);

                if (lang != "english")
                {
                    ApplyLocalizedTitles(await LocalizedTitleLoader.LoadAsync(SteamGamesXmlPath));
                }

                UpdateAllGameTitles(lang);
                _settingsService.TrySetString("Language", lang);
                await Task.Delay(200);

                await RefreshImagesForLanguageSwitch(lang);

                StatusText.Text = lang == "english"
                    ? $"Switched to English - displaying original titles"
                    : $"Switched to {lang} - using localized titles where available";
            }
            catch (Exception ex)
            {
                StatusProgress.IsIndeterminate = false;
                ClearProgress(ProgressContext.LanguageSwitch);
                StatusText.Text = "Language switch failed";
                AppLogger.LogDebug($"Language switch error: {ex}");

                // Return to the language still in effect. Otherwise the selector would show the failed
                // one, and picking that again raises no event. A newer selection is left alone.
                SteamLanguageResolver.OverrideLanguage = _currentLanguage;
                if (LanguageComboBox.SelectedItem as string == lang)
                {
                    LanguageComboBox.SelectedItem = _currentLanguage;
                }
                await _imageService.SetLanguage(_currentLanguage);

                await ShowMessageDialog("Language switch failed", "Unable to switch language. Please try again.");
                StatusText.Text = "Ready";
            }
        }

        private async Task ShowMessageDialog(string title, string message)
        {
            var dialog = new Window
            {
                Title = title,
                Width = 350,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                        new Button
                        {
                            Content = "OK",
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
                        }
                    }
                }
            };

            dialog.Opened += (_, _) =>
            {
                var panel = (StackPanel)dialog.Content!;
                ((Button)panel.Children[1]).Click += (_, _) => dialog.Close();
            };

            await dialog.ShowDialog(this);
        }

        private void OnWindowOpened(object? sender, EventArgs args)
        {
            if (_autoLoaded) return;
            _autoLoaded = true;
            _ = Task.Run(CleanupOldImageFailures);
            Dispatcher.UIThread.Post(async () =>
            {
                await RefreshAsync();
            });
        }

        private static void CleanupOldImageFailures()
        {
            try
            {
                new ImageFailureTrackingService().CleanupOldRecords();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error cleaning up old image failure records: {ex.Message}");
            }
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.PageDown &&
                e.Key != Key.PageUp &&
                e.Key != Key.Home &&
                e.Key != Key.End)
                return;

            var sv = GamesScrollViewer;
            if (sv == null)
                return;

            double? offset = null;
            var delta = sv.Viewport.Height;

            switch (e.Key)
            {
                case Key.PageDown when delta > 0:
                    offset = sv.Offset.Y + delta;
                    break;
                case Key.PageUp when delta > 0:
                    offset = sv.Offset.Y - delta;
                    break;
                case Key.Home:
                    offset = 0;
                    break;
                case Key.End:
                    offset = sv.Extent.Height - sv.Viewport.Height;
                    break;
            }

            if (offset.HasValue)
            {
                sv.Offset = new Vector(sv.Offset.X, Math.Max(0, offset.Value));
                e.Handled = true;
            }
        }

        private void CdnStatsTimer_Tick(object? sender, EventArgs e)
        {
            try
            {
                if (_imageService == null || StatusCdn == null)
                    return;

                var stats = _imageService.GetCdnStats();
                var pendingCount = _imageService.GetPendingRequestsCount();
                var hasActiveDownloads = pendingCount > 0 || stats.Values.Any(s => s.Active > 0);

                if (!hasActiveDownloads)
                {
                    StatusCdn.Text = string.Empty;
                    return;
                }

                StatusCdn.Text = CdnStatsFormatter.FormatCdnStats(stats);
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"CDN stats update error: {ex.Message}");
            }
        }

        private void OnWindowClosed(object? sender, EventArgs args)
        {
            if (_cdnStatsTimer != null)
            {
                _cdnStatsTimer.Stop();
                _cdnStatsTimer.Tick -= CdnStatsTimer_Tick;
            }

            GameListService.StatusChanged -= OnGameListStatusChanged;
            GameListService.ProgressChanged -= OnGameListProgressChanged;
            Opened -= OnWindowOpened;
            KeyDown -= OnWindowKeyDown;

            _imageService.Dispose();
            _sequentialLoadCts.Dispose();
        }

        private void GameCard_DoubleTapped(object? sender, TappedEventArgs e)
        {
            AppLogger.LogDebug($"GameCard_DoubleTapped: Event triggered");

            if (sender is Control element && element.DataContext is GameItem game)
            {
                AppLogger.LogDebug($"GameCard_DoubleTapped: Game item found - {game.ID} ({game.Title})");
                if (game.IsManagerAvailable)
                {
                    StartAchievementManager(game);
                }
                else
                {
                    StatusText.Text = "Achievement manager not found";
                }
            }
        }

        private void OnLaunchManagerClicked(object? sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.Tag is GameItem game)
            {
                if (game.IsManagerAvailable)
                {
                    StartAchievementManager(game);
                }
                else
                {
                    StatusText.Text = "Achievement manager not found";
                }
            }
        }

        private void OnLaunchGameClicked(object? sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.Tag is GameItem game)
            {
                StartGame(game);
            }
        }

        private static string DescribeManagerFailure() => GameLauncher.IsManagerAvailable
            ? "Failed to start the achievement manager"
            : "Achievement manager not found";

        private bool StartAchievementManager(GameItem game)
        {
            StatusText.Text = $"Launching achievement manager for {game.Title}...";
            StatusProgress.IsIndeterminate = true;

            lock (_progressLock)
            {
                if (_currentProgressContext == ProgressContext.None)
                {
                    StatusExtra.Text = string.Empty;
                }
            }

            bool launched = GameLauncher.LaunchAchievementManager(game);
            StatusProgress.IsIndeterminate = false;
            StatusText.Text = launched ? "Ready" : DescribeManagerFailure();
            return launched;
        }

        private void StartGame(GameItem game)
        {
            StatusText.Text = $"Launching {game.Title}...";
            StatusProgress.IsIndeterminate = true;

            lock (_progressLock)
            {
                if (_currentProgressContext == ProgressContext.None)
                {
                    StatusExtra.Text = string.Empty;
                }
            }

            bool launched = GameLauncher.Launch(game);
            StatusProgress.IsIndeterminate = false;
            StatusText.Text = launched ? "Ready" : $"Failed to launch {game.Title}";
        }

        // A banner, not StatusText: image loading overwrites the status line within seconds.
        private void ShowSteamProblem(string? problem)
        {
            SteamStatusText.Text = problem;
            SteamStatusBanner.IsVisible = problem != null;
        }

        private async Task RefreshAsync()
        {
            try
            {
                StatusText.Text = "Refresh";
                StatusProgress.IsIndeterminate = false;
                UpdateProgress(ProgressContext.InitialLoad, 0, "0%");

                var baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AchievoLab");
                var http = HttpClientProvider.Shared;
                // Task.Run, not a bare await: on a games.xml cache hit nothing inside RefreshAsync
                // actually yields, so the per-app ownership scan (one Steam call per owned game,
                // thousands of them) would run inline and freeze the UI thread.
                var apps = await Task.Run(() => GameCacheService.RefreshAsync(baseDir, _steamClient, http));
                var allGames = await BuildGameListAsync(apps);

                // Loaded even for English: the user can switch language while this is still running.
                var localizedTitles = await LocalizedTitleLoader.LoadAsync(SteamGamesXmlPath);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        _allGames.Clear();
                        _allGames.AddRange(allGames);

                        ApplyLocalizedTitles(localizedTitles);
                        UpdateAllGameTitles(_currentLanguage);

                        // Fill the grid from the list sorted by displayed title, and apply a search
                        // typed while the list was loading.
                        Games.Clear();
                        FilterGames(SearchBox.Text?.Trim());

                        StatusText.Text = _steamClient.Initialized
                            ? $"Loaded {_allGames.Count} games (Language: {_currentLanguage})"
                            : $"Steam unavailable - showing {_allGames.Count} games (Language: {_currentLanguage})";

                        StartSequentialImageLoading();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Error in RefreshAsync UI update: {ex}");
                    }
                });

                ShowSteamProblem(GameCacheService.DescribeSteamProblem(_steamClient.Initialized, apps));
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in RefreshAsync: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        if (!_steamClient.Initialized)
                        {
                            ShowSteamProblem(GameCacheService.DescribeSteamProblem(false, Array.Empty<SteamAppData>()));
                        }
                        StatusText.Text = $"Refresh failed: {ex.Message}";
                        ClearProgress(ProgressContext.InitialLoad);
                        StatusProgress.IsIndeterminate = false;
                    }
                    catch { }
                });
            }
        }

        private static Task<List<GameItem>> BuildGameListAsync(IEnumerable<SteamAppData> apps)
        {
            return Task.Run(() => apps.Select(GameItem.FromSteamApp).ToList());
        }

        private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
        {
            if (_searchDebounceTimer != null)
            {
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
        }

        private void OnSearchDebounceTimerTick(object? sender, EventArgs args)
        {
            _searchDebounceTimer?.Stop();
            var keyword = SearchBox.Text?.Trim();
            FilterGames(keyword);
        }

        private void FilterGames(string? keyword)
        {
            string kw = keyword ?? string.Empty;
            bool hasKeyword = kw.Length > 0;
            int index = 0;
            foreach (var game in _allGames)
            {
                if (hasKeyword)
                {
                    bool matchCurrentTitle = !string.IsNullOrEmpty(game.Title) &&
                                            game.Title.Contains(kw, StringComparison.OrdinalIgnoreCase);
                    bool matchEnglishTitle = !string.IsNullOrEmpty(game.EnglishTitle) &&
                                            game.EnglishTitle.Contains(kw, StringComparison.OrdinalIgnoreCase);
                    bool matchAppId = game.ID.ToString().Contains(kw);

                    if (!matchCurrentTitle && !matchEnglishTitle && !matchAppId)
                    {
                        continue;
                    }
                }

                while (index < Games.Count && !ReferenceEquals(Games[index], game))
                {
                    Games.RemoveAt(index);
                }

                if (index >= Games.Count)
                {
                    Games.Add(game);
                }

                index++;
            }

            while (Games.Count > index)
            {
                Games.RemoveAt(Games.Count - 1);
            }

            StatusText.Text = $"Showing {Games.Count} of {_allGames.Count} games";

            lock (_progressLock)
            {
                if (_currentProgressContext == ProgressContext.None)
                {
                    StatusProgress.Value = 0;
                    StatusExtra.Text = $"{Games.Count}/{_allGames.Count}";
                }
            }
#if DEBUG
            AppLogger.LogDebug($"FilterGames('{kw}') -> {Games.Count} items");
#endif
        }

        private void OnGameListStatusChanged(string message)
        {
            Dispatcher.UIThread.Post(() => StatusText.Text = message);
        }

        private void OnGameListProgressChanged(double progress)
        {
            UpdateProgress(ProgressContext.InitialLoad, progress, $"{progress:0}%");
        }

        private void UpdateProgress(ProgressContext context, double progress, string extraText)
        {
            Dispatcher.UIThread.Post(() =>
            {
                lock (_progressLock)
                {
                    if (_currentProgressContext == ProgressContext.None || (int)context <= (int)_currentProgressContext)
                    {
                        StatusProgress.Value = progress;
                        StatusExtra.Text = extraText;
                        _currentProgressContext = context;
                    }
                }
            });
        }

        private void ClearProgress(ProgressContext context)
        {
            Dispatcher.UIThread.Post(() =>
            {
                lock (_progressLock)
                {
                    if (context == _currentProgressContext)
                    {
                        StatusProgress.Value = 0;
                        StatusExtra.Text = string.Empty;
                        _currentProgressContext = ProgressContext.None;
                    }
                }
            });
        }

        private async void StartSequentialImageLoading(ProgressContext progressContext = ProgressContext.InitialLoad)
        {
            try
            {
                var oldCts = _sequentialLoadCts;
                _sequentialLoadCts = new CancellationTokenSource();
                oldCts.Cancel();
                oldCts.Dispose();

                var ct = _sequentialLoadCts.Token;
                var currentLanguage = _currentLanguage;

#if DEBUG
                AppLogger.LogDebug($"StartSequentialImageLoading: THREE-PHASE loading for {_allGames.Count} games in {currentLanguage}");
#endif

                Dispatcher.UIThread.Post(() => StatusText.Text = "Loading cached images...");

                // PHASE 1: Instant load of cached images
                var gamesMissingCover = new List<GameItem>();
                var gamesShowingEnglish = new List<GameItem>();
                const int phase1BatchSize = 50;
                int totalGames = _allGames.Count;
                var noIconPath = ImageLoadingHelper.GetNoIconPath();

                for (int i = 0; i < _allGames.Count; i += phase1BatchSize)
                {
                    try
                    {
                        if (ct.IsCancellationRequested || _currentLanguage != currentLanguage)
                            break;

                        double phase1Progress = (i * 33.0) / Math.Max(1, totalGames);
                        UpdateProgress(progressContext, phase1Progress, $"{i}/{totalGames}");

                        for (int j = 0; j < phase1BatchSize && (i + j) < _allGames.Count; j++)
                        {
                            var game = _allGames[i + j];
                            if (game.IconUri == noIconPath || ImageLoadingHelper.IsNoIcon(game.IconUri))
                            {
                                var plan = CoverLoadPlan.Create(currentLanguage, language =>
                                {
                                    var path = _imageService.TryGetCachedPath(game.ID, language, checkEnglishFallback: false);
                                    return File.Exists(path) ? path : null;
                                });

                                if (plan.CachedPath is { } cachedPath)
                                {
                                    Dispatcher.UIThread.Post(() => game.IconUri = cachedPath);
                                }

                                if (plan.Pass == CoverPass.LoadMissing)
                                {
                                    gamesMissingCover.Add(game);
                                }
                                else if (plan.Pass == CoverPass.ReplaceEnglish)
                                {
                                    gamesShowingEnglish.Add(game);
                                }
                            }
                        }

                        await Task.Delay(1, ct);
                    }
                    catch (OperationCanceledException) { break; }
#if DEBUG
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Phase 1 error at {i}: {ex.Message}");
                    }
#else
                    catch { }
#endif
                }

                UpdateProgress(progressContext, 33.0, $"{totalGames}/{totalGames}");

#if DEBUG
                AppLogger.LogDebug($"Phase 1 complete. No cover: {gamesMissingCover.Count}, English cover: {gamesShowingEnglish.Count}");
#endif

                if (gamesMissingCover.Count > 0)
                {
                    Dispatcher.UIThread.Post(() => StatusText.Text = $"Downloading missing {currentLanguage} covers...");
                }

                // PHASE 2: Games without any cover. Loads the target language, and SharedImageService
                // falls back to English itself, so these games need no further pass.
                const int phase2BatchSize = 5;

                for (int i = 0; i < gamesMissingCover.Count; i += phase2BatchSize)
                {
                    try
                    {
                        if (ct.IsCancellationRequested || _currentLanguage != currentLanguage)
                            break;

                        double phase2Progress = 33.0 + (i * 33.0) / Math.Max(1, gamesMissingCover.Count);
                        UpdateProgress(progressContext, phase2Progress, $"{i}/{gamesMissingCover.Count}");

                        var phase2Tasks = new List<Task>();
                        for (int j = 0; j < phase2BatchSize && (i + j) < gamesMissingCover.Count; j++)
                        {
                            var game = gamesMissingCover[i + j];
                            var tcs = new TaskCompletionSource<bool>();
                            Dispatcher.UIThread.Post(async () =>
                            {
                                try
                                {
                                    await game.LoadCoverAsync(_imageService);
                                    tcs.TrySetResult(true);
                                }
                                catch (Exception ex) { tcs.TrySetException(ex); }
                            });
                            phase2Tasks.Add(tcs.Task);
                        }

                        if (phase2Tasks.Count > 0)
                        {
                            await Task.WhenAll(phase2Tasks);
                        }

                        await Task.Delay(50, ct);
                    }
                    catch (OperationCanceledException) { break; }
#if DEBUG
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Phase 2 error at {i}: {ex.Message}");
                    }
#else
                    catch { }
#endif
                }

                UpdateProgress(progressContext, 66.0, $"{gamesMissingCover.Count}/{gamesMissingCover.Count}");

                // PHASE 3: Games showing a cached English cover until the target language is available
                if (gamesShowingEnglish.Count > 0)
                {
                    Dispatcher.UIThread.Post(() => StatusText.Text = $"Replacing English covers with {currentLanguage}...");

                    const int phase3BatchSize = 3;

                    for (int i = 0; i < gamesShowingEnglish.Count; i += phase3BatchSize)
                    {
                        try
                        {
                            if (ct.IsCancellationRequested || _currentLanguage != currentLanguage)
                                break;

                            double phase3Progress = 66.0 + (i * 34.0) / Math.Max(1, gamesShowingEnglish.Count);
                            UpdateProgress(progressContext, phase3Progress, $"{i}/{gamesShowingEnglish.Count}");

                            var phase3Tasks = new List<Task>();
                            for (int j = 0; j < phase3BatchSize && (i + j) < gamesShowingEnglish.Count; j++)
                            {
                                var game = gamesShowingEnglish[i + j];
                                var tcs = new TaskCompletionSource<bool>();
                                Dispatcher.UIThread.Post(async () =>
                                {
                                    try
                                    {
                                        await game.LoadCoverAsync(_imageService, languageOverride: null, forceReload: true);
                                        tcs.TrySetResult(true);
                                    }
                                    catch (Exception ex) { tcs.TrySetException(ex); }
                                });
                                phase3Tasks.Add(tcs.Task);
                            }

                            if (phase3Tasks.Count > 0)
                            {
                                await Task.WhenAll(phase3Tasks);
                            }

                            await Task.Delay(100, ct);
                        }
                        catch (OperationCanceledException) { break; }
#if DEBUG
                        catch (Exception ex)
                        {
                            AppLogger.LogDebug($"Phase 3 error at {i}: {ex.Message}");
                        }
#else
                        catch { }
#endif
                    }
                }

                ClearProgress(progressContext);
                Dispatcher.UIThread.Post(() => StatusText.Text = "Ready");

#if DEBUG
                AppLogger.LogDebug("Sequential image loading completed");
#endif
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"StartSequentialImageLoading error: {ex}");
                ClearProgress(progressContext);
            }
        }

        private async Task RefreshImagesForLanguageSwitch(string newLanguage)
        {
            await CleanSlateLanguageSwitcher.SwitchLanguageAsync(
                GamesView,
                Games,
                newLanguage,
                _allGames
            );

            StartSequentialImageLoading(ProgressContext.LanguageSwitch);
        }

        private static string SteamGamesXmlPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AchievoLab", "cache", "steam_games.xml");

        /// <summary>
        /// Assigns loaded titles to the games. Null, meaning they could not be read, keeps the existing titles.
        /// </summary>
        private void ApplyLocalizedTitles(Dictionary<int, Dictionary<string, string>>? titlesByApp)
        {
            if (titlesByApp == null) return;

            foreach (var game in _allGames)
            {
                if (titlesByApp.TryGetValue(game.ID, out var titles))
                {
                    game.LocalizedTitles = titles;
                }
            }
        }

        private void UpdateAllGameTitles(string language)
        {
            foreach (var game in _allGames)
            {
                game.UpdateDisplayTitle(language);
            }

            _allGames.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));

            var sortedGames = Games.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();

            for (int i = 0; i < sortedGames.Count; i++)
            {
                var currentItem = sortedGames[i];
                var currentIndex = Games.IndexOf(currentItem);

                if (currentIndex != i)
                {
                    Games.Move(currentIndex, i);
                }
            }

            _currentLanguage = language;
            AppLogger.LogDebug($"Updated and re-sorted all game titles to language: {language}");
        }
    }

    public class GameItem : System.ComponentModel.INotifyPropertyChanged, IImageLoadableItem
    {
        private string _displayTitle;
        public string Title
        {
            get => _displayTitle;
            set
            {
                if (_displayTitle != value)
                {
                    _displayTitle = value;
                    try
                    {
                        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Title)));
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogDebug($"Error in PropertyChanged for Title (ID: {ID}): {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }

        public string EnglishTitle { get; set; }
        public Dictionary<string, string> LocalizedTitles { get; set; } = new();
        public int ID { get; set; }
        public int AppId => ID;

        private string _iconUri;
        private volatile bool _isUpdatingIcon = false;

        public string IconUri
        {
            get => _iconUri;
            set
            {
                if (_isUpdatingIcon) return;

                try
                {
                    _isUpdatingIcon = true;

                    if (_iconUri != value)
                    {
                        _iconUri = value;
                        try
                        {
                            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IconUri)));
                        }
                        catch (Exception ex)
                        {
                            AppLogger.LogDebug($"Error in PropertyChanged for IconUri (ID: {ID}): {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    _isUpdatingIcon = false;
                }
            }
        }

        public string? ExePath { get; set; }
        public string? Arguments { get; set; }
        public string? UriScheme { get; set; }
        public bool IsManagerAvailable => GameLauncher.IsManagerAvailable;

        private bool _coverLoading;
        private string? _loadedLanguage;
        public bool IsCoverLoading => _coverLoading;

        public void ClearLoadingState()
        {
            _coverLoading = false;
            _loadedLanguage = null;
        }

        public bool IsCoverFromLanguage(string language)
        {
            return _loadedLanguage != null &&
                   string.Equals(_loadedLanguage, language, StringComparison.OrdinalIgnoreCase);
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public GameItem(string title, int id,
                         string? exePath = null,
                         string? arguments = null,
                         string? uriScheme = null)
        {
            EnglishTitle = title;
            _displayTitle = title;
            _iconUri = ImageLoadingHelper.GetNoIconPath();
            ID = id;
            ExePath = exePath;
            Arguments = arguments;
            UriScheme = uriScheme;
        }

        public void UpdateDisplayTitle(string language)
        {
            if (language == "english")
            {
                Title = EnglishTitle;
            }
            else if (LocalizedTitles.TryGetValue(language, out var localizedTitle) &&
                     !string.IsNullOrEmpty(localizedTitle))
            {
                Title = localizedTitle;
            }
            else
            {
                Title = EnglishTitle;
            }
        }

        public async Task LoadCoverAsync(SharedImageService imageService, string? languageOverride = null, bool forceReload = false)
        {
            if (_coverLoading)
                return;

            string currentLanguage = languageOverride ?? SteamLanguageResolver.GetSteamLanguage();
            var noIconPath = ImageLoadingHelper.GetNoIconPath();
            if (!forceReload && !string.IsNullOrEmpty(IconUri) && !ImageLoadingHelper.IsNoIcon(IconUri))
                return;

            _coverLoading = true;

            try
            {
                var (imagePath, loadedLanguage) = await ImageLoadingHelper.LoadWithEnglishFallbackAsync(
                    imageService,
                    ID,
                    currentLanguage,
                    onEnglishFallbackLoaded: (englishPath) =>
                    {
                        _loadedLanguage = "english";
                        Dispatcher.UIThread.Post(() =>
                        {
                            var globalLanguage = SteamLanguageResolver.GetSteamLanguage();
                            if (currentLanguage == globalLanguage)
                            {
                                IconUri = englishPath;
                            }
                        });
                    },
                    currentLanguageGetter: () => SteamLanguageResolver.GetSteamLanguage()
                );

                if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
                {
                    _loadedLanguage = loadedLanguage;
                    Dispatcher.UIThread.Post(() =>
                    {
                        var globalLanguage = SteamLanguageResolver.GetSteamLanguage();
                        if (currentLanguage == globalLanguage || _loadedLanguage == globalLanguage)
                        {
                            IconUri = imagePath;
                        }
                    });
                }
                else
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        // A load for the previous language ends without an image after a switch;
                        // it must not remove the cover the new language has shown since.
                        if (currentLanguage == SteamLanguageResolver.GetSteamLanguage())
                        {
                            IconUri = noIconPath;
                        }
                    });
                }
            }
            catch (OperationCanceledException) { }
#if DEBUG
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error loading image for {ID}: {ex.Message}");
#else
            catch
            {
#endif
                Dispatcher.UIThread.Post(() => IconUri = noIconPath);
            }
            finally
            {
                _coverLoading = false;
            }
        }

        public static GameItem FromSteamApp(SteamAppData app)
        {
#if DEBUG
            AppLogger.LogDebug($"Creating GameItem for {app.AppId} - {app.Title}");
#endif
            return new GameItem(app.Title,
                                app.AppId,
                                app.ExePath,
                                app.Arguments,
                                app.UriScheme);
        }
    }
}
