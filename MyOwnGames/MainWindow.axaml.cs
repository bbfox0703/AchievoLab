using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommonUtilities;
using MyOwnGames.Services;

namespace MyOwnGames
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        public ObservableCollection<GameEntry> GameItems { get; } = new();
        private List<GameEntry> AllGameItems { get; } = new();
        private readonly SharedImageService _imageService;
        private readonly GameDataService _dataService = new();
        private SteamApiService? _steamService;
        private bool _isShuttingDown = false;
        private CancellationTokenSource? _cancellationTokenSource;
        private CancellationTokenSource _sequentialLoadCts = new();

        // Held by whatever is changing the game list or its language: the startup load, a language
        // switch or a scan. They must not overlap.
        private readonly SemaphoreSlim _listGate = new(1, 1);

        // The running scan, without the UI work around it, so that closing can wait for its last save.
        private Task _scanTask = Task.CompletedTask;
        private DispatcherTimer? _searchDebounceTimer;
        private DispatcherTimer? _cdnStatsTimer;
        private WindowPlacementManager? _placementManager;

        private readonly string _detectedLanguage = GetDefaultLanguage();
        private readonly string _defaultLanguage = "english";

        private string _statusText = "Ready.";
        public string StatusText
        {
            get => _statusText;
            set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
        }

        private bool _isLoading;
        public bool IsLoading
        {
            get => _isLoading;
            set
            {
                if (_isLoading != value)
                {
                    _isLoading = value;
                    OnPropertyChanged();
                    IsProgressVisible = value;
                    if (value)
                    {
                        IsProgressIndeterminate = true;
                        ProgressPercentText = "";
                    }
                }
            }
        }

        private double _progressValue;
        public double ProgressValue
        {
            get => _progressValue;
            set { if (Math.Abs(_progressValue - value) > double.Epsilon) { _progressValue = value; OnPropertyChanged(); } }
        }

        // A scan reports 10 and then waits for Steam; from 30 on it counts games.
        private const double FirstCountedProgress = 30;

        private bool _isProgressIndeterminate = true;
        public bool IsProgressIndeterminate
        {
            get => _isProgressIndeterminate;
            set { if (_isProgressIndeterminate != value) { _isProgressIndeterminate = value; OnPropertyChanged(); } }
        }

        private void ReportProgress(double value)
        {
            ProgressValue = value;
            IsProgressIndeterminate = value < FirstCountedProgress;
            ProgressPercentText = IsProgressIndeterminate ? "" : $"{(int)value}%";
        }

        private bool _isProgressVisible;
        public bool IsProgressVisible
        {
            get => _isProgressVisible;
            set { if (_isProgressVisible != value) { _isProgressVisible = value; OnPropertyChanged(); } }
        }

        private string _progressPercentText = "";
        public string ProgressPercentText
        {
            get => _progressPercentText;
            set { if (_progressPercentText != value) { _progressPercentText = value; OnPropertyChanged(); } }
        }

        public new event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            try
            {
                if (!_isShuttingDown)
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
                }
            }
            catch (Exception ex) when (_isShuttingDown)
            {
                AppLogger.LogDebug($"Ignored exception during shutdown in OnPropertyChanged: {ex.Message}");
            }
        }

        private static string GetDefaultLanguage()
        {
            var culture = CultureInfo.CurrentCulture.Name;
            if (culture.Equals("zh-TW", StringComparison.OrdinalIgnoreCase))
                return "tchinese";
            if (culture.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                return "japanese";
            if (culture.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
                return "korean";
            if (culture.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                return "english";
            return "english";
        }

        private void ReorderLanguageOptions()
        {
            if (_detectedLanguage == "english")
                return;

            var detectedItem = LanguageComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Content?.ToString(), _detectedLanguage, StringComparison.OrdinalIgnoreCase));

            if (detectedItem != null)
            {
                LanguageComboBox.Items.Remove(detectedItem);
                LanguageComboBox.Items.Insert(0, detectedItem);
                AppLogger.LogDebug($"Moved detected language '{_detectedLanguage}' to first position, but defaulting to English");
            }
        }

        public MainWindow()
        {
            _imageService = new SharedImageService(HttpClientProvider.Shared);
            InitializeComponent();
            DataContext = this;

            // Restore last position/size/maximized state and keep it remembered.
            _placementManager = WindowPlacementManager.Attach(this, "MyOwnGames");

            // Set window icon
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "MyOwnGames.ico");
            if (File.Exists(iconPath))
                Icon = new WindowIcon(iconPath);

            // Rearrange language options: move detected OS language to first position
            ReorderLanguageOptions();

            // Set default selection to English
            var defaultItem = LanguageComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Content?.ToString(), _defaultLanguage, StringComparison.OrdinalIgnoreCase));
            if (defaultItem != null)
            {
                LanguageComboBox.SelectedItem = defaultItem;
            }

            // Subscribe to image download completion events
            _imageService.ImageDownloadCompleted += OnImageDownloadCompleted;

            // Initialize image service with default language
            var initialLanguage = GetCurrentLanguage();
            _ = _imageService.SetLanguage(initialLanguage);
            AppLogger.LogDebug($"Initialized with language: {initialLanguage}");

            // Initialize CDN statistics timer (updates every 2 seconds)
            _cdnStatsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _cdnStatsTimer.Tick += CdnStatsTimer_Tick;
            _cdnStatsTimer.Start();

            // Subscribe to keyboard events
            KeyDown += OnWindowKeyDown;

            // Subscribe to text changes for search debounce
            KeywordBox.TextChanged += KeywordBox_TextChanged;

            // Subscribe to password field changes
            ApiKeyBox.TextChanged += InputFields_TextChanged;
            SteamIdBox.TextChanged += InputFields_TextChanged;

            // Initialize search debounce timer
            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;

            // Load saved games after window is displayed
            Opened += MainWindow_Opened;

            // Clean up old failed download records on startup
            _ = CleanupOldFailedRecordsAsync();

            // Closing event
            Closing += OnWindowClosing;

            UpdateGetGamesButtonState();
        }

        private async void MainWindow_Opened(object? sender, EventArgs e)
        {
            Opened -= MainWindow_Opened;
            await LoadSavedGamesAsync();
        }

        private void OnImageDownloadCompleted(int appId, string? imagePath)
        {
            if (_isShuttingDown) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_isShuttingDown) return;

                try
                {
                    var gameEntry = AllGameItems.FirstOrDefault(g => g.AppId == appId);
                    if (gameEntry != null && !string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
                    {
                        gameEntry.TrySetCover(imagePath,
                            ImageLoadingHelper.DetermineLanguageFromPath(imagePath, gameEntry.CurrentLanguage));
                    }
                }
                catch when (_isShuttingDown)
                {
                    // Expected during teardown: the UI objects this touches are already gone.
                }
                catch (Exception ex)
                {
                    AppLogger.LogDebug($"Error updating UI for downloaded image {appId}: {ex.Message}");
                }
            });
        }

        private async Task CleanupOldFailedRecordsAsync()
        {
            try
            {
                await Task.Run(() => new ImageFailureTrackingService().CleanupOldRecords());
            }
            catch (Exception ex)
            {
                AppLogger.LogError("Error cleaning up old failed download records", ex);
            }
        }

        private async Task LoadSavedGamesAsync()
        {
            await _listGate.WaitAsync();
            IsLoading = true;
            try
            {
                StatusText = "Loading saved games...";

                var savedGames = await _dataService.LoadGamesWithLanguagesAsync();
                var exportInfo = await _dataService.GetExportInfoAsync();
                var currentLanguage = _imageService.GetCurrentLanguage();

                AllGameItems.Clear();
                AllGameItems.AddRange(await Task.Run(() => savedGames.ConvertAll(game => CreateEntry(game, currentLanguage))));

                // Honours a keyword that was typed while loading. Sets its own status, so ours comes after.
                FilterGameItems(KeywordBox.Text?.Trim());

                GamesScrollViewer.InvalidateMeasure();
                GamesScrollViewer.InvalidateArrange();

                StatusText = GameExportInfo.DescribeSavedGames(savedGames.Count, exportInfo);
                AppLogger.LogDebug($"Loaded {savedGames.Count} saved games from {_dataService.GetXmlFilePath()}");
            }
            catch (Exception ex)
            {
                StatusText = $"Error loading saved games: {ex.Message}";
                AppLogger.LogError("Error loading saved games", ex);
            }
            finally
            {
                IsLoading = false;
                _listGate.Release();
            }

            await RefreshCoversAsync();
        }

        private static GameEntry CreateEntry(MultiLanguageGameData game, string currentLanguage) => new()
        {
            AppId = game.AppId,
            NameEn = game.NameEn,
            LocalizedNames = new Dictionary<string, string>(game.LocalizedNames),
            CurrentLanguage = currentLanguage,
            IconUri = ImageLoadingHelper.GetNoIconPath()
        };

        /// <summary>
        /// Adds a game to the list, and to the grid if the keyword search shows it.
        /// </summary>
        private void AddEntry(GameEntry entry)
        {
            AllGameItems.Add(entry);
            if (entry.MatchesKeyword(KeywordBox.Text?.Trim()))
            {
                GameItems.Add(entry);
            }
        }

        private async void GetGamesButton_Click(object? sender, RoutedEventArgs e)
        {
            var apiKey = ApiKeyBox.Text?.Trim();
            var steamId64 = SteamIdBox.Text?.Trim();

            if (!InputValidator.IsValidApiKey(apiKey))
            {
                StatusText = "Invalid Steam API Key. It must be 32 hexadecimal characters.";
                return;
            }

            if (!InputValidator.IsValidSteamId64(steamId64))
            {
                StatusText = "Invalid SteamID64. It must be a 17-digit number starting with 7656119.";
                return;
            }

            // Round-scoped state. Everything below belongs to THIS run: an older run that is still
            // unwinding must not tear down the run that replaced it. Published before Stop is
            // enabled, or an early Stop would cancel nothing and leave this run unstoppable.
            var cts = new CancellationTokenSource();
            var previousCts = Interlocked.Exchange(ref _cancellationTokenSource, cts);
            previousCts?.Cancel();
            previousCts?.Dispose();
            var cancellationToken = cts.Token;

            SetControlsEnabledState(false);

            SteamApiService? steamService = null;
            string? backupPath = null;
            string finalStatus;
            bool gateHeld = false;

            try
            {
                // The startup load or a language switch may still be running.
                await _listGate.WaitAsync(cancellationToken);
                gateHeld = true;

                // Covers and localized names come from the same Store API, and the scan needs its
                // whole quota. The covers continue once the scan has ended.
                _sequentialLoadCts.Cancel();

                var selectedLanguage = GetCurrentLanguage();
                AppLogger.LogDebug($"Starting complete game scan for {selectedLanguage}, {AllGameItems.Count} games in the list");

                IsLoading = true;
                ReportProgress(0);
                StatusText = $"Scanning all games for {selectedLanguage} language data...";

                steamService = new SteamApiService(apiKey!);
                _steamService = steamService; // so shutdown can dispose whatever run is current

                var scanner = new GameListScanner(_dataService, steamService)
                {
                    Progress = new Progress<double>(ReportProgress),
                    StatusChanged = status => Dispatcher.UIThread.Post(() => StatusText = status),
                    GameRetrieved = game => RunOnUIThreadAsync(() => ShowRetrievedGame(game, selectedLanguage), cancellationToken),
                    OtherAccountArchived = path => RunOnUIThreadAsync(() =>
                    {
                        backupPath = path;
                        GameItems.Clear();
                        AllGameItems.Clear();
                    }, cancellationToken)
                };

                // On the thread pool, so that its last save does not depend on the UI thread, which
                // may be blocked waiting for exactly that while Windows shuts down.
                var scan = Task.Run(() => scanner.RunAsync(steamId64!, apiKey!, selectedLanguage, cancellationToken));
                _scanTask = scan;
                var result = await scan;

                foreach (var game in result.AlreadyNamed)
                {
                    var entry = AllGameItems.FirstOrDefault(g => g.AppId == game.AppId);
                    if (entry == null)
                    {
                        AddEntry(CreateEntry(game, selectedLanguage));
                    }
                    else
                    {
                        entry.SetLocalizedName(selectedLanguage, game.LocalizedNames[selectedLanguage]);
                        entry.CurrentLanguage = selectedLanguage;
                    }
                }

                finalStatus = result.Total == 0
                    ? "Steam returned no games. Check the SteamID, and that \"Game details\" is public in the profile's privacy settings. The saved list was not changed."
                    : $"Completed full scan: {result.Total} games processed with {selectedLanguage} data. Current list: {AllGameItems.Count} games. Saved to {_dataService.GetXmlFilePath()}";
                AppLogger.LogDebug(finalStatus);
            }
            catch (OperationCanceledException)
            {
                finalStatus = "Operation was cancelled.";
                AppLogger.LogDebug("Game retrieval was cancelled.");
            }
            catch (Exception ex)
            {
                finalStatus = "Error: " + ex.Message;
                AppLogger.LogError("Error retrieving games", ex);
            }

            if (backupPath != null)
            {
                finalStatus += $" The previous account's list was kept as {Path.GetFileName(backupPath)}.";
            }

            if (gateHeld)
            {
                _listGate.Release();
            }

            steamService?.Dispose();
            // Clear the shared field only if it still points at this run's service.
            Interlocked.CompareExchange(ref _steamService, null, steamService);

            // A superseded run must leave the UI alone — the run that replaced it owns the
            // progress bar and the enabled state of the buttons.
            if (_isShuttingDown || !ReferenceEquals(Volatile.Read(ref _cancellationTokenSource), cts))
                return;

            IsLoading = false;
            SetControlsEnabledState(true);

            // Names that arrived during the run may match the keyword now, or no longer.
            var keyword = KeywordBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                FilterGameItems(keyword);
            }
            StatusText = finalStatus;

            // However the run ended, the games it added still need their covers.
            await RefreshCoversAsync();
        }

        /// <summary>
        /// Runs <paramref name="action"/> on the UI thread. Cancelling ends the wait even while the
        /// UI thread is blocked.
        /// </summary>
        private static Task RunOnUIThreadAsync(Action action, CancellationToken cancellationToken) =>
            Dispatcher.UIThread.InvokeAsync(action).GetTask().WaitAsync(cancellationToken);

        private void ShowRetrievedGame(SteamGame game, string language)
        {
            var entry = AllGameItems.FirstOrDefault(g => g.AppId == game.AppId);
            var isNew = entry == null;

            entry ??= new GameEntry { AppId = game.AppId, IconUri = ImageLoadingHelper.GetNoIconPath() };
            entry.NameEn = game.NameEn ?? "";
            entry.CurrentLanguage = language;
            if (game.LocalizedNameResolved)
            {
                entry.SetLocalizedName(language, game.NameLocalized);
            }

            if (isNew)
            {
                AddEntry(entry);
            }
        }

        private void InputFields_TextChanged(object? sender, TextChangedEventArgs e)
        {
            UpdateGetGamesButtonState();
        }

        private void UpdateGetGamesButtonState()
        {
            var apiKey = ApiKeyBox.Text?.Trim();
            var steamId64 = SteamIdBox.Text?.Trim();
            GetGamesButton.IsEnabled = InputValidator.IsValidApiKey(apiKey) && InputValidator.IsValidSteamId64(steamId64);
        }

        private void SetControlsEnabledState(bool enabled)
        {
            ApiKeyBox.IsEnabled = enabled;
            SteamIdBox.IsEnabled = enabled;
            LanguageComboBox.IsEnabled = enabled;
            GetGamesButton.IsEnabled = enabled && InputValidator.IsValidApiKey(ApiKeyBox.Text?.Trim()) && InputValidator.IsValidSteamId64(SteamIdBox.Text?.Trim());
            StopButton.IsEnabled = !enabled;
        }

        private void StopButton_Click(object? sender, RoutedEventArgs e)
        {
            _cancellationTokenSource?.Cancel();
            StatusText = "Cancelling...";
            AppLogger.LogDebug("Get Game List operation cancelled by user.");

            // Deliberately not re-enabling the controls here. The run is still unwinding; letting
            // the user start a second run now would leave two runs writing the same XML, and the
            // first one would tear down the second. The end of GetGamesButton_Click
            // re-enables them once this run has actually stopped.
            StopButton.IsEnabled = false;
        }

        private void KeywordBox_TextChanged(object? sender, TextChangedEventArgs e)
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
            FilterGameItems(KeywordBox.Text?.Trim());
        }

        private void CdnStatsTimer_Tick(object? sender, EventArgs args)
        {
            try
            {
                if (_imageService == null || StatusCdn == null || _isShuttingDown)
                {
                    return;
                }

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

        private void FilterGameItems(string? keyword)
        {
            var shown = AllGameItems.Where(g => g.MatchesKeyword(keyword)).ToList();

            GameItems.Clear();
            foreach (var item in shown)
                GameItems.Add(item);

            StatusText = string.IsNullOrWhiteSpace(keyword)
                ? $"Showing {shown.Count} game(s)."
                : shown.Count > 0
                    ? $"Found {shown.Count} result(s) for \"{keyword}\"."
                    : $"No results found for \"{keyword}\".";
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.PageDown &&
                e.Key != Key.PageUp &&
                e.Key != Key.Down &&
                e.Key != Key.Up)
                return;

            var sv = GamesScrollViewer;
            if (sv == null)
                return;

            double offset = sv.Offset.Y;
            double delta = e.Key switch
            {
                Key.PageDown => sv.Viewport.Height,
                Key.PageUp => -sv.Viewport.Height,
                Key.Down => 100,
                Key.Up => -100,
                _ => 0
            };

            var target = Math.Max(0, Math.Min(offset + delta, sv.Extent.Height - sv.Viewport.Height));
            sv.Offset = new Vector(sv.Offset.X, target);
            e.Handled = true;
        }

        private void GameTile_DoubleTapped(object? sender, TappedEventArgs e)
        {
            if (sender is Border border && border.DataContext is GameEntry gameEntry)
            {
                LaunchRunGame(gameEntry.AppId);
            }
        }

        /// <summary>
        /// Brings the covers in line with the selected language and loads the missing ones.
        /// </summary>
        private async Task RefreshCoversAsync()
        {
            // A switch ends in loading the covers itself.
            if (!_isShuttingDown && !await ApplySelectedLanguageAsync())
            {
                StartSequentialImageLoading();
            }
        }

        private async void StartSequentialImageLoading()
        {
            try
            {
                if (_isShuttingDown) return;

                var oldCts = _sequentialLoadCts;
                _sequentialLoadCts = new CancellationTokenSource();
                oldCts.Cancel();
                oldCts.Dispose();

                var ct = _sequentialLoadCts.Token;
                var entries = AllGameItems.ToList();

                // PHASE 1: Instant load of cached images only, in English where the language has none
                var missing = new List<GameEntry>();
                var showingEnglish = new List<GameEntry>();

                foreach (var batch in entries.Chunk(50))
                {
                    foreach (var entry in batch)
                    {
                        switch (entry.ShowCachedCover((appId, language) => _imageService.TryGetCachedPath(appId, language)))
                        {
                            case CoverNeed.Missing: missing.Add(entry); break;
                            case CoverNeed.Upgrade: showingEnglish.Add(entry); break;
                        }
                    }

                    await Task.Delay(1, ct);
                }

                AppLogger.LogDebug($"Phase 1 complete. Total: {entries.Count}, without cover: {missing.Count}, showing English: {showingEnglish.Count}");

                // PHASE 2: Games without any cover. Each gets the selected language, or English
                // when there is none, so nothing is left to do for them afterwards.
                await LoadCoversAsync(missing, batchSize: 5, pauseMs: 50, ct);

                // PHASE 3: Games that already show English, so these can wait
                await LoadCoversAsync(showingEnglish, batchSize: 3, pauseMs: 100, ct);

                AppLogger.LogDebug("Sequential image loading completed");
            }
            catch (OperationCanceledException)
            {
                AppLogger.LogDebug("Sequential image loading cancelled");
            }
            catch (Exception ex)
            {
                AppLogger.LogError("Error loading covers", ex);
            }
        }

        private async Task LoadCoversAsync(List<GameEntry> entries, int batchSize, int pauseMs, CancellationToken ct)
        {
            foreach (var batch in entries.Chunk(batchSize))
            {
                ct.ThrowIfCancellationRequested();
                await Task.WhenAll(batch.Select(entry => entry.LoadCoverAsync(_imageService, forceReload: true)));
                await Task.Delay(pauseMs, ct);
            }
        }

        private void LaunchRunGame(int appId)
        {
            try
            {
                var baseDir = AppContext.BaseDirectory;
                var possiblePaths = new[]
                {
                    Path.Combine(baseDir, "RunGame.exe"),
                    Path.Combine(baseDir, "..", "RunGame", "RunGame.exe"),
                    Path.Combine(baseDir, "..", "..", "..", "..", "output", "Debug", "x64", "net10.0", "RunGame", "RunGame.exe")
                };

                string? runGameExePath = null;
                foreach (var path in possiblePaths)
                {
                    var fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath))
                    {
                        runGameExePath = fullPath;
                        break;
                    }
                }

                if (runGameExePath == null)
                {
                    StatusText = "RunGame.exe was not found. Please extract the AchievoLab folders side by side.";
                    AppLogger.LogWarning($"RunGame.exe not found in any of these locations:\n{string.Join("\n", possiblePaths.Select(Path.GetFullPath))}");
                    return;
                }

                AppLogger.LogDebug($"Launching {runGameExePath} for game {appId}");

                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = runGameExePath,
                    Arguments = appId.ToString(),
                    UseShellExecute = false,
                    CreateNoWindow = false,
                    WorkingDirectory = Path.GetDirectoryName(runGameExePath)
                });
            }
            catch (Exception ex)
            {
                StatusText = $"Could not start RunGame: {ex.Message}";
                AppLogger.LogError($"Error launching RunGame for game {appId}", ex);
            }
        }

        private bool _closePending;
        private bool _shutdownComplete;

        private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            if (_shutdownComplete)
            {
                return; // the Close() below re-entered this handler; let it through
            }

            StatusText = "Closing...";
            BeginShutdown();

            // A cancelled scan still saves the names it has fetched, and leaving now would lose them.
            // Windows must not be kept waiting by a cancelled close: it would take that as a refusal
            // to log off or shut down. So block for a moment instead.
            if (_scanTask.IsCompleted || e.CloseReason == WindowCloseReason.OSShutdown)
            {
                WaitForScan(TimeSpan.FromSeconds(4));
                FinishShutdown("window closing");
                return;
            }

            e.Cancel = true;

            // Closing again while the first request is still waiting must not cut it short.
            if (_closePending)
            {
                return;
            }
            _closePending = true;

            await Task.WhenAny(_scanTask, Task.Delay(TimeSpan.FromSeconds(15)));
            FinishShutdown("window closing after a scan");
            Close();
        }

        /// <summary>
        /// Last resort for when the process ends without the window having closed, such as after an
        /// unhandled exception.
        /// </summary>
        /// <remarks>
        /// The dispatcher no longer runs at this point, so anything awaited here on the UI thread
        /// would never continue and the process would hang.
        /// </remarks>
        public void OnProcessExit()
        {
            if (_shutdownComplete)
            {
                return;
            }

            _placementManager?.SavePlacement();
            BeginShutdown();
            WaitForScan(TimeSpan.FromSeconds(5));
        }

        private void BeginShutdown()
        {
            _isShuttingDown = true;
            _cancellationTokenSource?.Cancel();
            _sequentialLoadCts.Cancel();
        }

        private void WaitForScan(TimeSpan timeout)
        {
            try
            {
                if (!_scanTask.Wait(timeout))
                {
                    AppLogger.LogWarning("The scan did not finish saving in time");
                }
            }
            catch (AggregateException)
            {
                // Cancelled or failed, which its own handler reports. All that matters is that it ended.
            }
        }

        private void FinishShutdown(string reason)
        {
            if (_shutdownComplete)
            {
                return;
            }
            _shutdownComplete = true;

            try
            {
                _steamService?.Dispose();
                _steamService = null;

                _cancellationTokenSource?.Dispose();
                _cancellationTokenSource = null;
                _sequentialLoadCts.Dispose();

                _searchDebounceTimer?.Stop();
                _cdnStatsTimer?.Stop();

                _imageService.ImageDownloadCompleted -= OnImageDownloadCompleted;
                _imageService.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("Error during shutdown", ex);
            }

            AppLogger.LogDebug($"Shutdown completed ({reason})");
        }

        private string GetCurrentLanguage()
        {
            if (LanguageComboBox.SelectedItem is ComboBoxItem selectedItem)
            {
                return selectedItem.Content?.ToString() ?? _defaultLanguage;
            }
            return _defaultLanguage;
        }

        private async void LanguageComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (LanguageComboBox.SelectedItem != null)
            {
                await ApplySelectedLanguageAsync();
            }
        }

        /// <summary>
        /// Switches titles and covers to the language selected in the combo box, if it is not the
        /// current one.
        /// </summary>
        /// <remarks>
        /// Does nothing while the list is in use. The selection is not lost: a running switch checks
        /// it again before it ends, and the startup load and a scan end by calling this method.
        /// </remarks>
        /// <returns>True if a switch took place, in which case covers are being loaded.</returns>
        private async Task<bool> ApplySelectedLanguageAsync()
        {
            if (_isShuttingDown || !_listGate.Wait(0))
                return false;

            var switched = false;
            try
            {
                while (!_isShuttingDown && GetCurrentLanguage() is var newLanguage && newLanguage != _imageService.GetCurrentLanguage())
                {
                    AppLogger.LogDebug($"Language changed from {_imageService.GetCurrentLanguage()} to {newLanguage}");
                    StatusText = $"Switching to {newLanguage}...";

                    _sequentialLoadCts.Cancel();
                    await _imageService.SetLanguage(newLanguage);
                    switched = true;

                    foreach (var gameEntry in AllGameItems)
                    {
                        gameEntry.CurrentLanguage = newLanguage;
                    }

                    // Pass every game, or those the keyword hides would keep the old language's cover
                    await CleanSlateLanguageSwitcher.SwitchLanguageAsync(GamesGridView, GameItems, newLanguage, AllGameItems);

                    StatusText = $"Language switched to {newLanguage}. Loading images...";
                }
            }
            catch (Exception ex)
            {
                StatusText = "Error switching language";
                AppLogger.LogError("Error switching language", ex);
            }
            finally
            {
                _listGate.Release();
            }

            if (switched)
            {
                StartSequentialImageLoading();
            }
            return switched;
        }
    }
}
