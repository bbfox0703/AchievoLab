using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RunGame.Models;
using RunGame.Services;
using RunGame.Steam;
using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CommonUtilities;

namespace RunGame
{
    public partial class MainWindow : Window
    {
        private readonly long _gameId;
        private readonly ISteamUserStats _steamClient;
        private readonly GameStatsService _gameStatsService;
        private readonly StatsBatchWriter _statsWriter;
        private readonly DispatcherTimer _callbackTimer;
        private readonly DispatcherTimer _timeTimer;
        private readonly DispatcherTimer _achievementTimer;

        private readonly ObservableCollection<AchievementInfo> _achievements = new();
        private readonly ObservableCollection<StatInfo> _statistics = new();
        private List<AchievementInfo> _allAchievements = new();
        private readonly DispatcherTimer _searchDebounceTimer;

        private bool _isLoadingStats = false;

        // Counts replacements of _allAchievements. Icon loading outlives the rows it was started
        // for, so it compares this after every wait and stops once its rows are gone.
        private int _loadGeneration;

        // A failure to keep on screen until the user's next action. Every failed Store is followed by
        // a reload, whose own messages would otherwise replace the reason within half a second.
        private string? _notice;

        // Appended to the load summary when Steam says the user does not own the game.
        private string _ownershipWarning = string.Empty;
        private bool _closed;

        // Completionist protection ("防呆") opt-in; default ON. Persisted in the shared settings.json.
        private readonly ApplicationSettingsService _settingsService = new();
        private const string ProtectUnlockAllSettingKey = "RunGame.ProtectUnlockAllAchievements";
        private bool _protectUnlockAll = true;

        // Unlock time of the last successful "Set Timer", reused as the next dialog's default.
        // Scheduling a batch one achievement at a time otherwise re-seeds from DateTime.Now on every
        // open, so the minute silently drifts between dialogs and only the hour/seconds the user
        // actually touched stay put. Session-scoped: a remembered time is stale after a restart.
        private DateTime? _lastScheduledUnlockTime;

        // Close-confirmation state for pending scheduled unlocks. _closePromptOpen keeps a second
        // close attempt from stacking dialogs; _pendingTimersCloseConfirmed lets the programmatic
        // Close() that follows a "yes" fall straight through to teardown.
        private bool _closePromptOpen;
        private bool _pendingTimersCloseConfirmed;

        // Suppresses the SelectionChanged handler while the constructor seeds the language box.
        // Assigning SelectedItem raises SelectionChanged synchronously, so OnLanguageChanged used
        // to run a full schema load before LoadStatsAsync had even been started.
        private bool _initializing = true;

        // Background work that calls into native Steam (currently Store). OnWindowClosing waits for
        // it before disposing the Steam client, so the pipe and user handles are never released
        // while a thread pool thread is still using them.
        private Task? _pendingSteamWork;
        private bool _awaitingSteamWorkToClose;

        // New services
        private AchievementTimerService? _achievementTimerService;
        private MouseMoverService? _mouseMoverService;
        private AchievementIconService? _achievementIconService;

        public MainWindow() : this(0) { }

        public MainWindow(long gameId)
        {
            InitializeComponent();

            // Restore last position/size/maximized state and keep it remembered.
            WindowPlacementManager.Attach(this, "RunGame");

            _gameId = gameId;

            // Set window icon
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "RunGame.ico");
            if (File.Exists(iconPath))
                Icon = new WindowIcon(iconPath);

            // Set Steam AppID environment variable - some games require this
            Environment.SetEnvironmentVariable("SteamAppId", gameId.ToString());
            AppLogger.LogDebug($"Set SteamAppId environment variable to {gameId}");

            // Try modern Steam client first, fallback to legacy if needed
            _steamClient = CreateSteamClient(gameId);

            _gameStatsService = new GameStatsService(_steamClient, gameId);
            _statsWriter = new StatsBatchWriter(_gameStatsService);

            // Initialize timers (named handlers so OnWindowClosing can -= them)
            _callbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _callbackTimer.Tick += OnCallbackTimerTick;
            _callbackTimer.Start();

            _timeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timeTimer.Tick += OnTimeTimerTick;
            _timeTimer.Start();

            _achievementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _achievementTimer.Tick += OnAchievementTimerTick;

            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchDebounceTimer.Tick += OnSearchDebounceTimerTick;

            // Set up event handlers
            _gameStatsService.UserStatsReceived += OnUserStatsReceived;
            _gameStatsService.UserStatsStoreRejected += OnUserStatsStoreRejected;

            // Set window title
            string gameName = _steamClient.GetAppData((uint)gameId, "name") ?? gameId.ToString();
            string debugMode = AppLogger.IsDebugMode ? " [DEBUG MODE]" : "";
            this.Title = $"AchievoLab:RunGame | {gameName}{debugMode}";

            // Initialize language options
            InitializeLanguageComboBox();

            // Restore the completionist-protection opt-in (default ON)
            InitializeCompletionistProtection();

            // Set up list views
            AchievementListView.ItemsSource = _achievements;
            StatisticsListView.ItemsSource = _statistics;

            // Subscribe to search text changed
            SearchTextBox.TextChanged += OnSearchTextChanged;

            // Setup Debug mode label
            if (AppLogger.IsDebugMode)
            {
                DebugModeLabel.Text = "DEBUG MODE";
            }

            AppLogger.LogDebug($"RunGame started for game {gameId} in {(AppLogger.IsDebugMode ? "DEBUG" : "RELEASE")} mode");

            // Initialize new services
            _achievementTimerService = new AchievementTimerService(_statsWriter);
            _achievementTimerService.StatusUpdated += OnTimerStatusUpdated;
            _achievementTimerService.AchievementUnlocked += OnTimerAchievementUnlocked;
            _achievementTimerService.ScheduleRemoved += OnTimerScheduleRemoved;
            _achievementTimerService.ProtectionEnabled = _protectUnlockAll;
            // The Timer toggle is the master switch for scheduled unlocks; it starts off.
            _achievementTimerService.SchedulingEnabled = TimerToggleButton.IsChecked == true;

            // Get window handle for mouse service
            _mouseMoverService = new MouseMoverService(IntPtr.Zero); // Will be updated when window is shown

            // Initialize icon service
            _achievementIconService = new AchievementIconService(gameId);

            // Test game ownership before loading stats
            TestGameOwnership();

            // Start loading stats
            _ = LoadStatsAsync();

            // Subscribe to window events
            this.Closing += OnWindowClosing;
            this.Opened += OnWindowOpened;

            // Everything the language handler needs now exists, so let it run from here on.
            _initializing = false;
        }

        private void OnWindowOpened(object? sender, EventArgs e)
        {
            // Update mouse mover service with actual window handle
            var handle = this.TryGetPlatformHandle();
            if (handle != null && _mouseMoverService != null)
            {
                _mouseMoverService.Dispose();
                _mouseMoverService = new MouseMoverService(handle.Handle);
            }
        }

        private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            // Scheduled unlocks are held in memory by AchievementTimerService only, and this handler
            // is what disposes it — so confirm before any teardown runs, not after.
            if (!_pendingTimersCloseConfirmed)
            {
                if (_closePromptOpen)
                {
                    e.Cancel = true;
                    return;
                }

                var pending = _achievementTimerService?.GetAllScheduledAchievements();
                if (pending is { Count: > 0 })
                {
                    e.Cancel = true;
                    _closePromptOpen = true;
                    _ = ConfirmDiscardPendingTimersAsync(pending);
                    return;
                }
            }

            // A Store in flight is still calling into native Steam on a thread pool thread.
            // Disposing the client now would release the pipe out from under it, so hold the
            // window open and close again once that work has finished.
            var steamWork = _pendingSteamWork;
            if (steamWork is { IsCompleted: false })
            {
                e.Cancel = true;
                if (!_awaitingSteamWorkToClose)
                {
                    _awaitingSteamWorkToClose = true;
                    _ = CloseAfterSteamWorkAsync(steamWork);
                }
                return;
            }

            try
            {
                // Unsubscribe event handlers to prevent leaks
                _closed = true;
                _loadGeneration++;
                _gameStatsService.UserStatsReceived -= OnUserStatsReceived;
                _gameStatsService.UserStatsStoreRejected -= OnUserStatsStoreRejected;
                if (_achievementTimerService != null)
                {
                    _achievementTimerService.StatusUpdated -= OnTimerStatusUpdated;
                    _achievementTimerService.AchievementUnlocked -= OnTimerAchievementUnlocked;
                    _achievementTimerService.ScheduleRemoved -= OnTimerScheduleRemoved;
                }

                // Dispose services
                _achievementTimerService?.Dispose();
                _mouseMoverService?.Dispose();
                _achievementIconService?.Dispose();

                // Stop timers and unsubscribe Tick handlers so the timer instances (held
                // by the Avalonia Dispatcher until GC) don't keep MainWindow rooted.
                _callbackTimer.Stop(); _callbackTimer.Tick -= OnCallbackTimerTick;
                _timeTimer.Stop(); _timeTimer.Tick -= OnTimeTimerTick;
                _achievementTimer.Stop(); _achievementTimer.Tick -= OnAchievementTimerTick;
                _searchDebounceTimer.Stop(); _searchDebounceTimer.Tick -= OnSearchDebounceTimerTick;
                SearchTextBox.TextChanged -= OnSearchTextChanged;

                // Dispose Steam client to release Steam pipe and user handles
                if (_steamClient is IDisposable disposableSteamClient)
                {
                    AppLogger.LogDebug("Disposing Steam client");
                    disposableSteamClient.Dispose();
                }

                AppLogger.LogDebug("MainWindow closed and resources cleaned up");
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error during cleanup: {ex.Message}");
            }
        }

        /// <summary>
        /// Waits for in-flight native Steam work to finish, then re-closes the window. Called by
        /// <see cref="OnWindowClosing"/> after it cancels the close.
        /// </summary>
        private async Task CloseAfterSteamWorkAsync(Task steamWork)
        {
            try
            {
                StatusLabel.Text = "Finishing store operation before closing...";
                await steamWork.ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Pending Steam work faulted while closing: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _pendingSteamWork = null;
                _awaitingSteamWorkToClose = false;
                Close();
            }
        }

        /// <summary>
        /// Asks whether to discard scheduled unlocks that have not fired yet, then re-closes the
        /// window if the user agrees. Called by <see cref="OnWindowClosing"/> after it cancels the
        /// close, so a "no" simply leaves the window (and every timer) alone.
        /// </summary>
        private async Task ConfirmDiscardPendingTimersAsync(Dictionary<string, DateTime> pending)
        {
            try
            {
                const int previewCount = 5;
                var preview = string.Join("\n", pending
                    .OrderBy(kv => kv.Value)
                    .Take(previewCount)
                    .Select(kv => $"• {kv.Value:yyyy-MM-dd HH:mm:ss.f}  {kv.Key}"));
                if (pending.Count > previewCount)
                    preview += $"\n... and {pending.Count - previewCount} more";

                AppLogger.LogDebug($"Close requested with {pending.Count} pending scheduled unlock(s)");

                var confirmed = await ShowConfirmationDialog(
                    "Pending Scheduled Unlocks",
                    $"{pending.Count} scheduled unlock(s) have not fired yet. Timers are kept in " +
                    $"memory only, so closing RunGame cancels them:\n\n{preview}\n\nClose anyway?");

                if (!confirmed)
                {
                    AppLogger.LogDebug("Close cancelled - pending scheduled unlocks kept");
                    return;
                }

                AppLogger.LogDebug($"Discarding {pending.Count} pending scheduled unlock(s) on close");
                _pendingTimersCloseConfirmed = true;
                Close();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error confirming pending timers on close: {ex.Message}");
            }
            finally
            {
                _closePromptOpen = false;
            }
        }

        private void InitializeLanguageComboBox()
        {
            var languages = SteamLanguageResolver.SupportedLanguages.ToList();
            var osLanguage = SteamLanguageResolver.GetSteamLanguage(CultureInfo.CurrentUICulture);

            var orderedLanguages = new List<string> { osLanguage };
            if (!string.Equals(osLanguage, "english", StringComparison.OrdinalIgnoreCase))
            {
                orderedLanguages.Add("english");
            }

            orderedLanguages.AddRange(
                languages.Where(l => l != osLanguage && l != "english")
                         .OrderBy(l => l));

            foreach (var lang in orderedLanguages)
            {
                LanguageComboBox.Items.Add(lang);
            }

            var selected = languages.Contains(osLanguage) ? osLanguage : "english";
            LanguageComboBox.SelectedItem = selected;
        }

        private async Task LoadStatsAsync()
        {
            if (_isLoadingStats || _closed) return;

            _isLoadingStats = true;
            LoadingBar.IsVisible = true;
            StatusLabel.Text = WithNotice("Loading game statistics...");

            try
            {
                AppLogger.LogDebug("LoadStatsAsync: Requesting user stats...");
                bool success = await _gameStatsService.RequestUserStatsAsync();
                AppLogger.LogDebug($"LoadStatsAsync: RequestUserStatsAsync returned {success}");
                if (!success)
                {
                    StatusLabel.Text = WithNotice(_steamClient is UnavailableSteamClient
                        ? "Steam is not available. Start Steam, sign in, then close this window and open the game again from AnSAM."
                        : "Failed to request user stats from Steam");
                    LoadingBar.IsVisible = false;
                }
            }
            catch (Exception ex)
            {
                StatusLabel.Text = WithNotice($"Error loading stats: {ex.Message}");
                LoadingBar.IsVisible = false;
            }
            finally
            {
                _isLoadingStats = false;
            }
        }

        private string WithNotice(string status) => _notice == null ? status : $"{_notice} — {status}";

        private void OnUserStatsReceived(object? sender, UserStatsReceivedEventArgs e)
        {
            AppLogger.LogDebug($"MainWindow.OnUserStatsReceived - GameId: {e.GameId}, Result: {e.Result}, UserId: {e.UserId}");

            Dispatcher.UIThread.Post(async () =>
            {
                if (_closed) return;

                int generation = _loadGeneration;
                try
                {
                    if (e.Result != 1)
                    {
                        AppLogger.LogDebug($"UserStatsReceived failed with result: {e.Result}");
                        StatusLabel.Text = WithNotice($"Error retrieving stats: {StatusText.DescribeSteamResult(e.Result)}");
                        return;
                    }

                    string currentLanguage = LanguageComboBox.SelectedItem as string ?? "english";
                    AppLogger.LogDebug($"Loading schema for language: {currentLanguage}");

                    if (!_gameStatsService.LoadUserGameStatsSchema(currentLanguage))
                    {
                        StatusLabel.Text = WithNotice("Failed to load game schema");
                        return;
                    }

                    LoadingBar.IsVisible = true;
                    generation = ReplaceRows(edits: null);
                    await FinishLoadingAsync(generation);
                }
                catch (Exception ex)
                {
                    AppLogger.LogDebug($"Error in OnUserStatsReceived: {ex.GetType().Name}: {ex.Message}");
                    AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                    StatusLabel.Text = WithNotice($"Error loading stats: {ex.Message}");
                }
                finally
                {
                    if (generation == _loadGeneration)
                        LoadingBar.IsVisible = false;
                }
            });
        }

        /// <summary>
        /// Handles a refusal by Steam's servers, which arrives after Store or a timer has already
        /// reported success.
        /// </summary>
        private void OnUserStatsStoreRejected(object? sender, UserStatsStoreRejectedEventArgs e)
        {
            Dispatcher.UIThread.Post(() => RefreshAfterFailure(StatusText.DescribeStoreRejection(e.Result)));
        }

        /// <summary>
        /// Rebuilds the achievement and statistic rows from Steam's current state and the loaded schema.
        /// </summary>
        /// <param name="edits">Ticks and edited values to put back, or null to discard them.</param>
        /// <returns>The new load generation.</returns>
        private int ReplaceRows(StagedEdits? edits)
        {
            var superseded = _allAchievements;
            foreach (var achievement in superseded)
            {
                achievement.PropertyChanged -= OnAchievementPropertyChanged;
            }

            // Read and hand over in one go: the timer service must not see a state that an unlock
            // committed in between has already outdated, nor one that is only pending.
            var fresh = new List<AchievementInfo>();
            _statsWriter.RunExclusive(() =>
            {
                fresh = _gameStatsService.GetAchievements();
                _achievementTimerService?.UpdateAchievementSnapshot(fresh.Select(a => new AchievementState(
                    a.Id, a.IsAchieved, a.IsProtected, AchievementCompletionDetector.IsUnlockAllAchievement(a))));
                LoadStatistics();
            });

            _allAchievements = fresh;
            _loadGeneration++;

            foreach (var achievement in _allAchievements)
            {
                achievement.PropertyChanged += OnAchievementPropertyChanged;
            }

            UpdateScheduledTimesDisplay(restoreTicks: true);
            edits?.ApplyTo(_allAchievements, _statistics);
            ApplyFilter();
            ReleaseSupersededIcons(superseded);

            AppLogger.LogDebug($"Rows replaced - {_allAchievements.Count} achievements, {_statistics.Count} statistics");
            return _loadGeneration;
        }

        /// <summary>
        /// Reports the loaded rows and fetches their icons, the visible ones first. Hidden rows load
        /// silently afterwards so that they are ready when the filter is cleared.
        /// </summary>
        private async Task FinishLoadingAsync(int generation)
        {
            string summary = WithNotice(
                $"Retrieved {_allAchievements.Count} achievements and {_statistics.Count} statistics{_ownershipWarning}");
            StatusLabel.Text = summary;

            var visible = _achievements.ToList();
            var visibleSet = new HashSet<AchievementInfo>(visible);
            var hidden = _allAchievements.Where(a => !visibleSet.Contains(a)).ToList();

            await LoadAchievementIconsAsync(visible, generation, summary);
            if (generation != _loadGeneration) return;

            LoadingBar.IsVisible = false;
            // A failure stays on screen rather than giving way to the timer overview.
            if (_notice == null)
                _achievementTimerService?.NotifyStatsReloaded();

            // Not awaited: the load itself is done, and the caller hides the progress bar on return.
            _ = LoadAchievementIconsAsync(hidden, generation, progressPrefix: null);
        }

        /// <summary>
        /// Releases the icon bitmaps of an achievement list that has been replaced.
        /// </summary>
        /// <remarks>
        /// AchievementInfo disposes the previous bitmap in its IconImage setter, but a reload
        /// discards the whole list at once, so that setter never runs for those instances and every
        /// decoded icon was left for the finalizer. Setting IconImage to null drives the existing
        /// setter, which disposes correctly.
        ///
        /// Queued at Background priority so it lands after the UI has rebound and rendered the new
        /// list — disposing a bitmap that is still being drawn is not safe.
        /// </remarks>
        private static void ReleaseSupersededIcons(List<AchievementInfo> superseded)
        {
            if (superseded.Count == 0)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                foreach (var achievement in superseded)
                {
                    achievement.IconImage = null;
                }
            }, DispatcherPriority.Background);
        }

        /// <summary>
        /// Fills the visible list from the rows that match the search text and the lock-state toggles.
        /// </summary>
        /// <remarks>
        /// Runs in one go on the UI thread. It is cheap, and with a wait in the middle a filter pass
        /// could finish after a reload and bring back rows that Store no longer looks at.
        /// </remarks>
        private void ApplyFilter()
        {
            string searchText = SearchTextBox.Text ?? string.Empty;
            bool showLockedOnly = ShowLockedButton.IsChecked == true;
            bool showUnlockedOnly = ShowUnlockedButton.IsChecked == true;

            bool Contains(string? text) =>
                !string.IsNullOrEmpty(text) && text.Contains(searchText, StringComparison.OrdinalIgnoreCase);

            _achievements.Clear();
            foreach (var achievement in _allAchievements)
            {
                bool matchesSearch = searchText.Length == 0 ||
                    Contains(achievement.Name) ||
                    Contains(achievement.Description) ||
                    Contains(achievement.EnglishName) ||
                    Contains(achievement.EnglishDescription) ||
                    Contains(achievement.Id);

                bool matchesFilter = (!showLockedOnly && !showUnlockedOnly) ||
                    (showLockedOnly && !achievement.IsAchieved) ||
                    (showUnlockedOnly && achievement.IsAchieved);

                if (matchesSearch && matchesFilter)
                {
                    _achievements.Add(achievement);
                }
            }
        }

        private void ApplyFilterAndReport()
        {
            ApplyFilter();
            StatusLabel.Text = WithNotice($"Showing {_achievements.Count} of {_allAchievements.Count} achievements");
        }

        private void LoadStatistics()
        {
            _statistics.Clear();
            var stats = _gameStatsService.GetStatistics();

            foreach (var stat in stats)
            {
                _statistics.Add(stat);
            }

            bool hasStatistics = _statistics.Count > 0;
            EnableStatsEditingCheckBox.IsEnabled = hasStatistics;
            if (!hasStatistics)
            {
                EnableStatsEditingCheckBox.IsChecked = false;
                EnableStatsEditingCheckBox.Content = "No statistics available for this game";
            }
            else
            {
                EnableStatsEditingCheckBox.Content = "I understand that modifying stats can cause issues";
            }
        }

        private async void OnRefresh(object sender, RoutedEventArgs e)
        {
            try
            {
                _notice = null;
                await LoadStatsAsync();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnRefresh: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                StatusLabel.Text = $"Refresh failed: {ex.Message}";
                LoadingBar.IsVisible = false;
            }
        }

        private async void OnStore(object sender, RoutedEventArgs e)
        {
            try
            {
                _notice = null;

                var plan = StorePlan.Create(
                    _allAchievements,
                    _achievements,
                    _statistics,
                    EnableStatsEditingCheckBox.IsChecked == true,
                    HasTimer,
                    _protectUnlockAll);

                if (plan.Refusal != null)
                {
                    ShowErrorDialog(plan.Refusal);
                    return;
                }

                if (!await ShowConfirmationDialog("Confirm Changes", plan.Confirmation))
                {
                    return;
                }

                await ExecuteStoreAsync(plan);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnStore: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                RefreshAfterFailure($"Store failed: {ex.Message}");
            }
        }

        private bool HasTimer(AchievementInfo achievement) =>
            _achievementTimerService?.GetScheduledTime(achievement.Id) != null;

        private async Task ExecuteStoreAsync(StorePlan plan)
        {
            // Show loading indicator and disable Store button to prevent multiple clicks
            LoadingBar.IsVisible = true;
            StoreButton.IsEnabled = false;
            StatusLabel.Text = "Storing changes...";

            StoreResult result;
            try
            {
                var work = Task.Run(() => StoreRunner.Execute(plan, _statsWriter));
                // Kept on a field so OnWindowClosing can defer teardown until these native Steam
                // calls have finished, rather than releasing the pipe out from under them.
                _pendingSteamWork = work;
                result = await work;
            }
            finally
            {
                _pendingSteamWork = null;
                LoadingBar.IsVisible = false;
                StoreButton.IsEnabled = true;
            }

            // By id: a reload may have replaced the rows while Steam was busy.
            foreach (var change in result.Achievements)
            {
                foreach (var achievement in _allAchievements.Where(a => a.Id == change.Id))
                {
                    achievement.IsAchieved = change.Unlock;
                    achievement.ResetStaging();
                }
            }

            if (result.Failure != null)
            {
                RefreshAfterFailure(result.Failure);
                return;
            }

            string prefix = AppLogger.IsDebugMode ? "[DEBUG MODE] Fake stored" : "Successfully stored";
            StatusLabel.Text = $"{prefix} {result.Achievements.Count} achievements and {result.StatisticsWritten} statistics. Refreshing...";
            _ = ReloadAfterAsync(TimeSpan.FromMilliseconds(500));
        }

        /// <summary>
        /// Shows why a write failed and reloads Steam's real state. The reason stays in the status bar
        /// through the reload.
        /// </summary>
        private void RefreshAfterFailure(string reason)
        {
            AppLogger.LogDebug($"Refreshing after failure: {reason}");
            _notice = reason;
            StatusLabel.Text = WithNotice("Refreshing data from Steam...");
            _ = ReloadAfterAsync(TimeSpan.FromMilliseconds(300));
        }

        private async Task ReloadAfterAsync(TimeSpan delay)
        {
            try
            {
                await Task.Delay(delay);
                await LoadStatsAsync();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error reloading stats: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Stages the ticked state for every modifiable achievement currently in view. Only the
        /// checkboxes change — nothing reaches Steam until Store is pressed.
        /// </summary>
        /// <param name="desired">The value to write into each checkbox, given its current state.</param>
        /// <param name="action">Verb used in the log and status line.</param>
        private void StageAll(Func<AchievementInfo, bool> desired, string action)
        {
            // Scoped to the visible list so a filtered-out achievement is never staged behind the
            // user's back — what you see is what these buttons touch.
            var editable = _achievements.Where(a => !a.IsProtected).ToList();

            foreach (var achievement in editable)
            {
                achievement.DesiredAchieved = desired(achievement);
            }

            ReportStagedChanges($"{action} {editable.Count} achievement(s)");
            AppLogger.LogDebug($"{action} {editable.Count} achievements");
        }

        /// <summary>
        /// Updates the status line with how many changes are staged and waiting for Store.
        /// </summary>
        private void ReportStagedChanges(string prefix) =>
            StatusLabel.Text = StatusText.DescribeStagedChanges(prefix, _allAchievements, HasTimer);

        private void OnLockAll(object sender, RoutedEventArgs e) => StageAll(_ => false, "Unticked");

        private void OnUnlockAll(object sender, RoutedEventArgs e) => StageAll(_ => true, "Ticked");

        private void OnInvertAll(object sender, RoutedEventArgs e) =>
            StageAll(a => !a.DesiredAchieved, "Inverted");

        private void OnResetStagedChanges(object sender, RoutedEventArgs e)
        {
            // Resets everything, not just the visible rows, so nothing stays staged out of sight.
            // A tick that belongs to a scheduled timer is left alone — it records a commitment
            // already made, and withdrawing it is what "Reset Ticked Timers" is for.
            int kept = 0;
            foreach (var achievement in _allAchievements)
            {
                if (HasTimer(achievement))
                {
                    if (achievement.IsModified) kept++;
                    continue;
                }
                achievement.ResetStaging();
            }

            StatusLabel.Text = kept > 0
                ? $"Discarded staged changes. {kept} tick(s) kept for scheduled timers."
                : "Discarded all staged changes.";
            AppLogger.LogDebug($"Staged changes reset ({kept} kept for scheduled timers)");
        }

        private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Start();
        }

        private void OnShowLockedToggle(object sender, RoutedEventArgs e)
        {
            if (ShowLockedButton.IsChecked == true && ShowUnlockedButton.IsChecked == true)
            {
                ShowUnlockedButton.IsChecked = false;
            }
            ApplyFilterAndReport();
        }

        private void OnShowUnlockedToggle(object sender, RoutedEventArgs e)
        {
            if (ShowLockedButton.IsChecked == true && ShowUnlockedButton.IsChecked == true)
            {
                ShowLockedButton.IsChecked = false;
            }
            ApplyFilterAndReport();
        }

        private async void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
        {
            // The constructor's SelectedItem assignment fires this synchronously, before
            // LoadStatsAsync has requested anything from Steam. Running then meant a redundant
            // schema load (with its synchronous disk I/O and retry backoff) and a flash of the
            // wrong status text while the window was still being built.
            if (_initializing || _gameStatsService == null)
                return;

            // async void: an escaping exception would take the process down, so nothing may leave
            // this method. Matches OnRefresh and OnSearchDebounceTimerTick.
            int generation = _loadGeneration;
            try
            {
                _notice = null;
                string currentLanguage = LanguageComboBox.SelectedItem as string ?? "english";

                LoadingBar.IsVisible = true;

                if (!_gameStatsService.LoadUserGameStatsSchema(currentLanguage))
                {
                    StatusLabel.Text = "Failed to load game schema";
                    return;
                }

                // Only the texts change, so what the user has staged stays.
                var edits = StagedEdits.Capture(_allAchievements, _statistics);
                generation = ReplaceRows(edits);
                await FinishLoadingAsync(generation);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnLanguageChanged: {ex.GetType().Name}: {ex.Message}");
                StatusLabel.Text = $"Error switching language: {ex.Message}";
            }
            finally
            {
                if (generation == _loadGeneration)
                    LoadingBar.IsVisible = false;
            }
        }

        private async void OnSetTimer(object sender, RoutedEventArgs e)
        {
            _notice = null;

            // Same input as Store: the checkboxes. Ticking a locked achievement says "I want this
            // unlocked" — Store does it now, Set Timer does it at a time you choose.
            var staged = _allAchievements
                .Where(a => a.IsModified && !a.IsProtected)
                .ToList();

            var selectedAchievements = staged.Where(a => a.DesiredAchieved).ToList();
            var stagedLocks = staged.Where(a => !a.DesiredAchieved).ToList();

            if (stagedLocks.Count > 0)
            {
                ShowErrorDialog(
                    $"A timer can only unlock achievements, but {stagedLocks.Count} of the ticked " +
                    $"changes would LOCK an achievement ({string.Join(", ", stagedLocks.Take(5).Select(a => a.Id))}). " +
                    $"Re-tick those, or apply them with Store instead.");
                return;
            }

            if (selectedAchievements.Count == 0)
            {
                ShowErrorDialog("Tick the locked achievements you want to unlock, then press Set Timer.");
                return;
            }

            // Pending timers keep their tick, so they are in here too. They must not move along with a
            // newly ticked achievement.
            selectedAchievements = TimerPlanner.SelectForScheduling(selectedAchievements, HasTimer, out int unchangedTimers);
            bool isReschedule = selectedAchievements.All(HasTimer);

            // Completionist protection ("防呆"): mirror the Store guard on the timer path so a game's
            // "unlock every achievement" achievement cannot be scheduled to unlock before every other
            // achievement is unlocked or already scheduled. Opt-in / default ON.
            string completionistSkipNote = string.Empty;
            if (_protectUnlockAll)
            {
                var batchSet = new HashSet<AchievementInfo>(selectedAchievements);

                // An achievement "will be unlocked" if it is already unlocked, is being scheduled in
                // this same batch, or already has an active scheduled timer.
                bool WillBeUnlocked(AchievementInfo a) =>
                    a.IsAchieved
                    || batchSet.Contains(a)
                    || HasTimer(a);

                var blockedCompletionists = AchievementCompletionDetector.FindUnsafeCompletionists(
                    _allAchievements, selectedAchievements, WillBeUnlocked, out int stillPendingForTimer);

                foreach (var blocked in blockedCompletionists)
                {
                    selectedAchievements.Remove(blocked);
                }

                if (blockedCompletionists.Count > 0)
                {
                    if (selectedAchievements.Count == 0)
                    {
                        ShowErrorDialog(
                            $"Completionist protection is ON. \"{string.Join(", ", blockedCompletionists.Select(a => a.Id))}\" " +
                            $"can only be scheduled once every other achievement is unlocked or already scheduled " +
                            $"({stillPendingForTimer} still pending). Schedule the rest first, or turn off the \"Protect Completionist\" button to override.");
                        return;
                    }

                    completionistSkipNote =
                        $" (skipped {blockedCompletionists.Count} completionist achievement(s): " +
                        $"{string.Join(", ", blockedCompletionists.Select(a => a.Id))} — schedule them after the others)";
                    StatusLabel.Text = "Completionist protection: skipped" + completionistSkipNote;
                }
            }

            try
            {
                var dialogResult = await ShowTimerDialog(selectedAchievements, isReschedule);

                if (dialogResult.HasValue)
                {
                    var unlockTime = dialogResult.Value;

                    if (unlockTime <= DateTime.Now)
                    {
                        ShowErrorDialog("Unlock time must be in the future");
                        return;
                    }

                    // Timers keep running behind the dialog, and a reload replaces the rows, so go by
                    // id and leave out what has been unlocked in the meantime.
                    var batchIds = selectedAchievements.Select(a => a.Id).ToHashSet();
                    batchIds.ExceptWith(_allAchievements.Where(a => a.IsAchieved).Select(a => a.Id));

                    if (_protectUnlockAll)
                    {
                        var conflict = TimerPlanner.FindOrderConflict(
                            _allAchievements, batchIds, unlockTime, id => _achievementTimerService?.GetScheduledTime(id));
                        if (conflict != null)
                        {
                            ShowErrorDialog(conflict);
                            return;
                        }
                    }

                    int scheduledCount = batchIds.Count(
                        id => _achievementTimerService?.ScheduleAchievement(id, unlockTime) == true);
                    UpdateScheduledTimesDisplay();

                    if (scheduledCount < batchIds.Count)
                    {
                        ShowErrorDialog($"Only {scheduledCount} of {batchIds.Count} achievement(s) were scheduled: the time has passed.");
                        return;
                    }

                    if (scheduledCount == 0)
                    {
                        ShowErrorDialog("Nothing was scheduled: the selected achievements are already unlocked.");
                        return;
                    }

                    // Seed the next dialog so scheduling the rest of the batch keeps this minute.
                    _lastScheduledUnlockTime = unlockTime;

                    // The Timer toggle gates the whole scheduler, so scheduling while it is off would
                    // otherwise queue something that silently never fires.
                    var pausedNote = TimerToggleButton.IsChecked == true
                        ? string.Empty
                        : " — TIMER IS OFF, nothing will unlock until you press Start Timer";

                    var unchangedNote = unchangedTimers > 0
                        ? $" ({unchangedTimers} existing timer(s) left unchanged)"
                        : string.Empty;

                    var formattedTime = unlockTime.ToString("yyyy-MM-dd HH:mm:ss.f");
                    StatusLabel.Text =
                        $"{(isReschedule ? "Rescheduled" : "Scheduled")} {scheduledCount} achievement(s) to unlock at {formattedTime}{unchangedNote}{completionistSkipNote}{pausedNote}";
                }
                else
                {
                    AppLogger.LogDebug("Set Timer dialog was cancelled by user");
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnSetTimer: {ex.Message}");
                ShowErrorDialog($"Error setting timer: {ex.Message}");
            }
        }

        private async Task<DateTime?> ShowTimerDialog(List<AchievementInfo> achievements, bool isReschedule)
        {
            var dialog = new Window
            {
                Title = "Set Achievement Unlock Time",
                Width = 450,
                Height = 450,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false
            };

            // Reuse the last scheduled time so a batch keeps the same date/hour/minute and only the
            // seconds need bumping. Falls back to one hour from now when nothing was scheduled yet,
            // or when the remembered time has already passed (OnSetTimer would reject it anyway).
            var defaultTime = _lastScheduledUnlockTime is { } remembered && remembered > DateTime.Now
                ? remembered
                : DateTime.Now.AddHours(1);

            // Split into whole minutes (TimePicker has no seconds column) plus the sub-minute
            // remainder for the seconds box, truncated to the box's 0.1s resolution. Seeding
            // SelectedTime with a TimeOfDay that still carries seconds double-counts them when the
            // two controls are composed back together on OK.
            var defaultTimeOfDay = new TimeSpan(defaultTime.Hour, defaultTime.Minute, 0);
            var defaultSeconds = Math.Truncate((decimal)(defaultTime.TimeOfDay - defaultTimeOfDay).TotalSeconds * 10m) / 10m;

            var tcs = new TaskCompletionSource<DateTime?>();

            var stack = new StackPanel { Margin = new Thickness(20), Spacing = 10 };

            stack.Children.Add(new TextBlock
            {
                Text = "Select the date and time when the achievement should be unlocked:",
                TextWrapping = TextWrapping.Wrap
            });

            stack.Children.Add(new TextBlock
            {
                Text = isReschedule
                    ? $"Existing timers that will MOVE to this time ({achievements.Count}):"
                    : $"Achievements to be scheduled ({achievements.Count}):",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeight.SemiBold
            });

            stack.Children.Add(new TextBlock
            {
                Text = string.Join("\n", achievements.Take(5).Select(a => $"• {a.Id}: {a.Name}")) +
                       (achievements.Count > 5 ? $"\n... and {achievements.Count - 5} more" : ""),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 120
            });

            var datePicker = new DatePicker { SelectedDate = new DateTimeOffset(defaultTime.Date) };
            stack.Children.Add(datePicker);

            stack.Children.Add(new TextBlock { Text = "Time:" });
            var timePicker = new TimePicker { SelectedTime = defaultTimeOfDay };
            stack.Children.Add(timePicker);

            stack.Children.Add(new TextBlock { Text = "Seconds (0.0 – 59.9):" });
            var secondsBox = new NumericUpDown { Value = defaultSeconds, Minimum = 0, Maximum = 59.9m, Increment = 0.1m, FormatString = "0.0" };
            stack.Children.Add(secondsBox);

            var buttonPanel = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };

            var okButton = new Button { Content = "Set Timer" };
            okButton.Click += (_, _) =>
            {
                var selectedDate = datePicker.SelectedDate?.Date ?? defaultTime.Date;
                var selectedTime = timePicker.SelectedTime ?? defaultTimeOfDay;
                // Compose via exact decimal ticks: casting 0.1-step decimals to double and using
                // AddSeconds loses precision (e.g. 1.2s would render as 1.1 after ".f" truncation).
                decimal seconds = secondsBox.Value ?? 0m;
                var unlockTime = selectedDate.Add(selectedTime).AddTicks((long)(seconds * TimeSpan.TicksPerSecond));
                tcs.TrySetResult(unlockTime);
                dialog.Close();
            };

            var cancelButton = new Button { Content = "Cancel" };
            cancelButton.Click += (_, _) =>
            {
                tcs.TrySetResult(null);
                dialog.Close();
            };

            buttonPanel.Children.Add(okButton);
            buttonPanel.Children.Add(cancelButton);
            stack.Children.Add(buttonPanel);

            dialog.Content = stack;
            dialog.Closed += (_, _) => tcs.TrySetResult(null);

            await dialog.ShowDialog(this);
            return await tcs.Task;
        }

        private void OnResetAllTimers(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_achievementTimerService == null)
                {
                    ShowErrorDialog("Timer service is not available");
                    return;
                }

                var scheduledAchievements = _achievementTimerService.GetAllScheduledAchievements();
                if (scheduledAchievements.Count == 0)
                {
                    ShowErrorDialog("No active timers to reset");
                    return;
                }

                foreach (var achievementId in scheduledAchievements.Keys)
                {
                    _achievementTimerService.CancelSchedule(achievementId);
                    // The tick recorded the schedule's intent, so withdraw it with the schedule.
                    _allAchievements.FirstOrDefault(a => a.Id == achievementId)?.ResetStaging();
                }

                StatusLabel.Text = $"Reset {scheduledAchievements.Count} active timer(s)";
                AppLogger.LogDebug($"Reset all timers - {scheduledAchievements.Count} timers cancelled");

                UpdateScheduledTimesDisplay();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnResetAllTimers: {ex.Message}");
            }
        }

        private void OnResetSelectedTimers(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_achievementTimerService == null)
                {
                    ShowErrorDialog("Timer service is not available");
                    return;
                }

                // Keyed off the ticks, like Store and Set Timer — a scheduled achievement keeps its
                // tick as the standing "I want this unlocked" intent until the timer fires.
                var selectedAchievements = _allAchievements
                    .Where(a => a.IsModified && !a.IsProtected)
                    .ToList();

                if (selectedAchievements.Count == 0)
                {
                    ShowErrorDialog("Tick the achievements whose timers you want to cancel, or use Reset All Timers.");
                    return;
                }

                int resetCount = 0;
                foreach (var achievement in selectedAchievements)
                {
                    var scheduledTime = _achievementTimerService.GetScheduledTime(achievement.Id);
                    if (scheduledTime.HasValue)
                    {
                        _achievementTimerService.CancelSchedule(achievement.Id);
                        achievement.ScheduledUnlockTime = null;
                        // The intent is withdrawn along with the schedule.
                        achievement.ResetStaging();
                        resetCount++;
                    }
                }

                if (resetCount == 0)
                {
                    ShowErrorDialog("None of the ticked achievements have active timers");
                    return;
                }

                StatusLabel.Text = $"Reset {resetCount} timer(s) for ticked achievements";
                AppLogger.LogDebug($"Reset selected timers - {resetCount} timers cancelled");

                UpdateScheduledTimesDisplay();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in OnResetSelectedTimers: {ex.Message}");
            }
        }

        /// <summary>
        /// Brings the Scheduled Time column in line with the timer service.
        /// </summary>
        /// <param name="restoreTicks">
        /// True after the rows were rebuilt, which drops the tick that stands for a pending timer.
        /// Otherwise a row the user has unticked, to reschedule another one on its own, stays unticked.
        /// </param>
        private void UpdateScheduledTimesDisplay(bool restoreTicks = false)
        {
            if (_achievementTimerService == null) return;

            var scheduledAchievements = _achievementTimerService.GetAllScheduledAchievements();

            foreach (var achievement in _allAchievements)
            {
                if (scheduledAchievements.TryGetValue(achievement.Id, out var scheduledTime))
                {
                    achievement.ScheduledUnlockTime = scheduledTime;
                    if (restoreTicks)
                        achievement.DesiredAchieved = true;
                }
                else
                {
                    achievement.ScheduledUnlockTime = null;
                }
            }
        }

        private void OnAutoMouseMove(object sender, RoutedEventArgs e)
        {
            if (_mouseMoverService != null)
            {
                bool enabled = AutoMouseMoveButton.IsChecked == true;
                _mouseMoverService.IsEnabled = enabled;
                AutoMouseMoveButton.Content = enabled ? "Stop Auto Mouse" : "Auto Mouse";
                // Keep the detailed ToolTip from the XAML; the button Content already reflects state.
                AppLogger.LogDebug($"Auto mouse movement {(enabled ? "enabled" : "disabled")}");
            }
        }

        private void InitializeCompletionistProtection()
        {
            if (_settingsService.TryGetBool(ProtectUnlockAllSettingKey, out bool stored))
            {
                _protectUnlockAll = stored;
            }
            else
            {
                _protectUnlockAll = true; // default ON
            }

            // Programmatic IsChecked assignment does not raise Click, so the handler won't run here.
            ProtectUnlockAllButton.IsChecked = _protectUnlockAll;
        }

        private void OnToggleUnlockAllProtection(object sender, RoutedEventArgs e)
        {
            _protectUnlockAll = ProtectUnlockAllButton.IsChecked == true;
            _settingsService.TrySetBool(ProtectUnlockAllSettingKey, _protectUnlockAll);
            if (_achievementTimerService != null)
                _achievementTimerService.ProtectionEnabled = _protectUnlockAll;

            StatusLabel.Text = _protectUnlockAll
                ? "Completionist protection ON: an 'unlock all achievements' achievement is blocked until every other achievement is unlocked."
                : "Completionist protection OFF: an 'unlock all achievements' achievement can be unlocked at any time (use this for DLC-added achievements).";
            AppLogger.LogDebug($"Completionist protection set to {_protectUnlockAll}");
        }

        private void OnTimerToggle(object sender, RoutedEventArgs e)
        {
            bool on = TimerToggleButton.IsChecked == true;

            // Master switch: pausing keeps every schedule, it just stops them being committed.
            // Anything that came due while paused is committed on resume, in scheduled-time order.
            if (_achievementTimerService != null)
                _achievementTimerService.SchedulingEnabled = on;

            if (on)
            {
                _achievementTimer.Start();
                TimerToggleButton.Content = "Stop Timer";
            }
            else
            {
                _achievementTimer.Stop();
                TimerToggleButton.Content = "Start Timer";
            }

            UpdateTimerStatusIndicator(on);
            // Repaint right away instead of leaving the old text until the next 1s tick.
            UpdateNextUnlockCountdown();
        }

        private void OnTimeTimerTick(object? sender, EventArgs e)
        {
            CurrentTimeLabel.Text = $"Current Time: {DateTime.Now:yyyy/MM/dd HH:mm:ss}";
            // Driven from here rather than _achievementTimer so the "paused" warning still appears
            // (and stays current) while the Timer toggle — and with it _achievementTimer — is off.
            UpdateNextUnlockCountdown();
        }

        private void OnCallbackTimerTick(object? sender, EventArgs e)
        {
            _steamClient.RunCallbacks();
        }

        private void OnSearchDebounceTimerTick(object? sender, EventArgs e)
        {
            try
            {
                _searchDebounceTimer.Stop();
                ApplyFilterAndReport();
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in search debounce timer: {ex.GetType().Name}: {ex.Message}");
                AppLogger.LogDebug($"Stack trace: {ex.StackTrace}");
                StatusLabel.Text = $"Search error: {ex.Message}";
            }
        }

        private void OnAchievementTimerTick(object? sender, EventArgs e)
        {
            TimerStatusLabel.Text = DateTime.Now.Second % 2 == 0 ? "*" : "-";
        }

        private async Task<bool> ShowConfirmationDialog(string title, string message)
        {
            // Height follows the message: callers pass anything from one line to a multi-line list
            // of pending timers, and a fixed height clipped the buttons off the longer ones.
            var dialog = new Window
            {
                Title = title,
                Width = 450,
                MinHeight = 160,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false
            };

            var tcs = new TaskCompletionSource<bool>();

            var stack = new StackPanel { Margin = new Thickness(20), Spacing = 15 };

            // Scrolls, because Store lists every single change and the buttons have to stay reachable.
            stack.Children.Add(new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap
                }
            });

            var buttonPanel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };

            var yesButton = new Button { Content = "Yes" };
            yesButton.Click += (_, _) =>
            {
                tcs.TrySetResult(true);
                dialog.Close();
            };

            var noButton = new Button { Content = "No" };
            noButton.Click += (_, _) =>
            {
                tcs.TrySetResult(false);
                dialog.Close();
            };

            buttonPanel.Children.Add(yesButton);
            buttonPanel.Children.Add(noButton);
            stack.Children.Add(buttonPanel);

            dialog.Content = stack;
            dialog.Closed += (_, _) => tcs.TrySetResult(false);

            await dialog.ShowDialog(this);
            return await tcs.Task;
        }

        private void ShowErrorDialog(string message)
        {
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    StatusLabel.Text = $"Error: {message}";
                    AppLogger.LogDebug($"Error dialog: {message}");
                });
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error showing error dialog: {ex.Message}");
            }
        }

        private void TestGameOwnership()
        {
            // Without Steam every question is answered with "no", which says nothing about the game.
            if (_steamClient is UnavailableSteamClient) return;

            try
            {
                bool ownsGame = _steamClient.IsSubscribedApp((uint)_gameId);
                AppLogger.LogDebug($"Game ownership check for {_gameId}: {ownsGame}");

                string? gameName = _steamClient.GetAppData((uint)_gameId, "name");
                AppLogger.LogDebug($"Game name: {gameName ?? "Unknown"}");

                string? gameType = _steamClient.GetAppData((uint)_gameId, "type");
                AppLogger.LogDebug($"Game type: {gameType ?? "Unknown"}");

                string? gameState = _steamClient.GetAppData((uint)_gameId, "state");
                AppLogger.LogDebug($"Game state: {gameState ?? "Unknown"}");

                if (!ownsGame)
                {
                    _ownershipWarning = " — Warning: Steam reports you don't own this game";
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error testing game ownership: {ex.Message}");
            }
        }

        /// <summary>
        /// Loads icons in small batches until done or until the rows have been replaced.
        /// </summary>
        /// <param name="achievements">The rows to load icons for.</param>
        /// <param name="generation">The load generation the rows belong to.</param>
        /// <param name="progressPrefix">Status text to show progress behind, or null for none.</param>
        private async Task LoadAchievementIconsAsync(
            List<AchievementInfo> achievements, int generation, string? progressPrefix)
        {
            const int batchSize = 10;
            int processed = 0;
            string? shown = progressPrefix;

            foreach (var batch in achievements.Chunk(batchSize))
            {
                await Task.WhenAll(batch.Select(a => LoadIconAsync(a, generation)));
                if (generation != _loadGeneration) return;

                processed += batch.Length;

                // Only ever replaces its own text, so errors and timer messages stay readable.
                if (shown != null && StatusLabel.Text == shown)
                {
                    shown = processed < achievements.Count
                        ? $"{progressPrefix} — loading icons {processed}/{achievements.Count}"
                        : progressPrefix;
                    StatusLabel.Text = shown;
                }

                await Task.Delay(1);
                if (generation != _loadGeneration) return;
            }

            AppLogger.LogDebug($"Finished loading icons for {achievements.Count} achievements");
        }

        /// <summary>
        /// Loads the icon for an achievement's current state. Drops the result when the row was
        /// replaced or changed state while the download ran.
        /// </summary>
        private async Task LoadIconAsync(AchievementInfo achievement, int generation)
        {
            if (_achievementIconService == null) return;

            bool isAchieved = achievement.IsAchieved;
            string iconFileName = achievement.IconUrl;
            if (string.IsNullOrEmpty(iconFileName)) return;

            try
            {
                var iconPath = await _achievementIconService.GetAchievementIconAsync(
                    achievement.Id, iconFileName, isAchieved);

                if (string.IsNullOrEmpty(iconPath) || generation != _loadGeneration || achievement.IsAchieved != isAchieved)
                    return;

                achievement.IconImage = new Bitmap(iconPath);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error loading icon for {achievement.Id}: {ex.Message}");
            }
        }

        private async void OnAchievementPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AchievementInfo.IsAchieved) && sender is AchievementInfo achievement)
                await LoadIconAsync(achievement, _loadGeneration);
        }

        private void UpdateTimerStatusIndicator(bool isActive)
        {
            if (isActive)
            {
                TimerStatusText.Text = "\U0001F7E2 Timer On";
                TimerStatusText.Foreground = new SolidColorBrush(Colors.Green);
            }
            else
            {
                TimerStatusText.Text = "\u26AA Timer Off";
                TimerStatusText.Foreground = new SolidColorBrush(Colors.Gray);
            }
        }

        /// <summary>
        /// Refreshes the label beside the timer indicator, once a second. With the Timer toggle on
        /// it counts down to the next scheduled unlock; with it off it warns that pending schedules
        /// are paused, since the toggle is the master switch and nothing will fire until it is on.
        /// </summary>
        private void UpdateNextUnlockCountdown()
        {
            var scheduled = _achievementTimerService?.GetAllScheduledAchievements();
            bool on = TimerToggleButton.IsChecked == true;

            if (scheduled is not { Count: > 0 })
            {
                NextUnlockText.Text = on ? "no scheduled unlocks" : string.Empty;
                return;
            }

            if (!on)
            {
                NextUnlockText.Text = $"⏸ {scheduled.Count} scheduled unlock(s) paused — press Start Timer";
                return;
            }

            var next = scheduled.OrderBy(kv => kv.Value).First();

            // Clamp: a due entry can sit here for up to one tick before the service commits it.
            var remaining = next.Value - DateTime.Now;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;

            var eta = remaining.TotalHours >= 1
                ? $"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}"
                : $"{remaining.Minutes}:{remaining.Seconds:00}";

            var name = _allAchievements.FirstOrDefault(a => a.Id == next.Key)?.Name;
            if (string.IsNullOrWhiteSpace(name))
                name = next.Key;

            NextUnlockText.Text = scheduled.Count > 1
                ? $"⏳ next: {name} in {eta} (+{scheduled.Count - 1} queued)"
                : $"⏳ next: {name} in {eta}";
        }

        private void OnTimerStatusUpdated(string status)
        {
            Dispatcher.UIThread.Post(() =>
            {
                StatusLabel.Text = status;
            });
        }

        private void OnTimerAchievementUnlocked(string achievementId)
        {
            Dispatcher.UIThread.Post(() =>
            {
                // Nothing is left to do for an unlocked achievement, including a reschedule made while
                // the unlock was being written.
                _achievementTimerService?.CancelSchedule(achievementId);

                var achievement = _allAchievements.FirstOrDefault(a => a.Id == achievementId);
                if (achievement == null) return;

                if (!achievement.IsAchieved)
                {
                    achievement.IsAchieved = true;
                    achievement.UnlockTime = DateTime.Now;
                }

                // Steam now holds this, so clear any tick the user had staged for it.
                achievement.ResetStaging();
                achievement.ScheduledUnlockTime = null;
                AppLogger.LogDebug($"UI updated for timer-unlocked achievement: {achievementId}");
            });
        }

        private void OnTimerScheduleRemoved(string achievementId, string reason)
        {
            Dispatcher.UIThread.Post(() =>
            {
                StatusLabel.Text = reason;

                // The user may have scheduled it again before this ran.
                var achievement = _allAchievements.FirstOrDefault(a => a.Id == achievementId);
                if (achievement == null || HasTimer(achievement)) return;

                achievement.ScheduledUnlockTime = null;
                achievement.ResetStaging();
            });
        }

        private ISteamUserStats CreateSteamClient(long gameId)
        {
            // The constructor acquires the Steam pipe and global user handle before it decides
            // whether Initialized is true, and Dispose is the only thing that gives them back
            // (there is no finalizer). Falling through without disposing
            // leaked both for the life of the process.
            SteamGameClient? legacyClient = null;
            try
            {
                AppLogger.LogDebug("Using Legacy SteamGameClient for Steam execution simulation...");
                legacyClient = new SteamGameClient(gameId);

                if (legacyClient.Initialized)
                {
                    AppLogger.LogDebug("Legacy SteamGameClient initialized successfully - can simulate game execution");
                    var initialized = legacyClient;
                    legacyClient = null; // ownership transfers to the caller
                    return initialized;
                }

                AppLogger.LogDebug("Legacy SteamGameClient failed to initialize");
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Legacy SteamGameClient creation failed: {ex.Message}");
            }
            finally
            {
                legacyClient?.Dispose();
            }

            AppLogger.LogWarning("Steam is not available; achievements and statistics cannot be loaded");
            return new UnavailableSteamClient();
        }
    }
}
