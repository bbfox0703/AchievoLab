using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CommonUtilities;

namespace RunGame.Services
{
    /// <summary>
    /// Immutable snapshot of one achievement's state, pushed from the UI thread to the timer service.
    /// Lets the completionist ordering/guard run entirely off the timer thread without ever reading
    /// UI-thread-owned mutable collections (e.g. GameStatsService's achievement definition list).
    /// </summary>
    public readonly record struct AchievementState(string Id, bool IsAchieved, bool IsProtected, bool IsCompletionist);

    /// <summary>
    /// Manages scheduled achievement unlocks with automatic batching to minimize Steam API calls.
    /// </summary>
    /// <remarks>
    /// A schedule leaves the service in one of four ways: its unlock is committed
    /// (<see cref="AchievementUnlocked"/>), it is cancelled, or it is dropped because of completionist
    /// protection or repeated refusals by Steam (<see cref="ScheduleRemoved"/>). Until then it stays
    /// queued; a failed attempt is taken back out of Steam's pending buffer and tried again later.
    /// </remarks>
    public class AchievementTimerService : IDisposable
    {
        /// <summary>How often a schedule is tried before it is given up.</summary>
        public const int MaxAttempts = 8;

        private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);

        /// <summary>
        /// One pending unlock. Rescheduling replaces the object, so comparing references tells
        /// whether an entry is still the one a commit was started for.
        /// </summary>
        private sealed class Schedule(DateTime timeUtc)
        {
            public DateTime TimeUtc { get; } = timeUtc;
            public int Attempts { get; set; }
            public DateTime NotBeforeUtc { get; set; }
        }

        private readonly StatsBatchWriter _writer;
        private readonly TimeProvider _clock;
        private readonly ITimer _timer;

        // _state guards _schedules, _snapshot and _retryAllAfterUtc, which the timer thread, the UI
        // thread and Store's background thread all touch. Never call the writer while holding it: the
        // writer calls back into OnAchievementsCommitted and MayStillUnlock.
        private readonly object _state = new();
        private readonly Dictionary<string, Schedule> _schedules = new();
        private readonly Dictionary<string, AchievementState> _snapshot = new();

        // Set after StoreStats failed. That concerns every schedule, and holding all of them back also
        // keeps the order the user set.
        private DateTime _retryAllAfterUtc;

        private volatile bool _disposed;

        // Guards against overlapping timer callbacks: a single pass can perform Steam I/O that takes
        // longer than the interval.
        private int _inCallback;

        // Written from the UI thread, read on the timer thread.
        private volatile bool _schedulingEnabled;
        private volatile bool _protectionEnabled = true;

        /// <summary>
        /// Gets or sets whether completionist protection is enabled (mirrors the UI opt-in).
        /// When true, a completionist achievement is only unlocked once every other (non-protected)
        /// achievement is already unlocked.
        /// </summary>
        public bool ProtectionEnabled
        {
            get => _protectionEnabled;
            set => _protectionEnabled = value;
        }

        /// <summary>
        /// Gets or sets whether scheduled unlocks are actually committed — the master switch behind
        /// the UI's Start/Stop Timer button. Defaults to <c>false</c>; the owner is expected to
        /// mirror the toggle onto it.
        /// <para>
        /// Pausing keeps every schedule intact: nothing is cancelled and nothing is committed.
        /// Schedules that fall due while paused are committed on the first tick after resuming,
        /// still in ascending scheduled-time order, so the write order the user set is preserved.
        /// Pausing also stops such a backlog between two distinct times.
        /// </para>
        /// </summary>
        public bool SchedulingEnabled
        {
            get => _schedulingEnabled;
            set
            {
                if (_schedulingEnabled == value)
                    return;

                _schedulingEnabled = value;
                AppLogger.LogDebug($"Scheduled unlocks {(value ? "resumed" : "paused")}");
            }
        }

        /// <summary>
        /// Occurs when the service status changes (e.g., stats stored, a commit failed).
        /// </summary>
        public event Action<string>? StatusUpdated;

        /// <summary>
        /// Occurs when a scheduled achievement is unlocked and committed.
        /// The string parameter is the achievement ID that was unlocked.
        /// </summary>
        public event Action<string>? AchievementUnlocked;

        /// <summary>
        /// Occurs when the service drops a schedule without unlocking the achievement.
        /// The parameters are the achievement ID and the reason to show.
        /// </summary>
        public event Action<string, string>? ScheduleRemoved;

        /// <summary>
        /// Initializes a new instance of the <see cref="AchievementTimerService"/> class and starts
        /// checking for due schedules.
        /// </summary>
        /// <param name="writer">Writes to Steam; shared with Store so the two never mix batches.</param>
        /// <param name="timeProvider">Clock and timer source, or null for the system's.</param>
        public AchievementTimerService(StatsBatchWriter writer, TimeProvider? timeProvider = null)
        {
            _writer = writer;
            _clock = timeProvider ?? TimeProvider.System;
            _writer.AchievementsCommitted += OnAchievementsCommitted;

            // Check every 100ms so scheduled unlocks fire at 0.1-second resolution.
            _timer = _clock.CreateTimer(CheckScheduledAchievements, null, TickInterval, TickInterval);

            AppLogger.LogDebug("AchievementTimerService initialized");
        }

        private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

        /// <summary>
        /// Schedules an achievement to be unlocked at a specific time, replacing any earlier schedule.
        /// </summary>
        /// <param name="achievementId">The unique achievement identifier.</param>
        /// <param name="unlockTime">The date and time when the achievement should be unlocked.</param>
        /// <returns>False if the time has already passed, in which case nothing changes.</returns>
        public bool ScheduleAchievement(string achievementId, DateTime unlockTime)
        {
            // Normalize to UTC so DST shifts don't shift the schedule.
            // Unspecified kind is treated as Local (typical for callers using DateTime.Now-based input).
            var unlockUtc = unlockTime.Kind == DateTimeKind.Utc
                ? unlockTime
                : unlockTime.ToUniversalTime();

            if (unlockUtc <= UtcNow)
            {
                AppLogger.LogDebug($"Unlock time {unlockTime} is in the past, ignoring schedule for {achievementId}");
                return false;
            }

            lock (_state)
            {
                _schedules[achievementId] = new Schedule(unlockUtc);
            }
            AppLogger.LogDebug($"Scheduled achievement {achievementId} to unlock at {unlockTime}");
            return true;
        }

        /// <summary>
        /// Cancels a previously scheduled achievement unlock.
        /// </summary>
        /// <param name="achievementId">The unique achievement identifier.</param>
        public void CancelSchedule(string achievementId)
        {
            bool removed;
            lock (_state)
            {
                removed = _schedules.Remove(achievementId);
            }
            if (removed)
            {
                AppLogger.LogDebug($"Cancelled scheduled unlock for achievement {achievementId}");
            }
        }

        /// <summary>
        /// Gets the scheduled unlock time for a specific achievement.
        /// </summary>
        /// <param name="achievementId">The unique achievement identifier.</param>
        /// <returns>The scheduled unlock time, or null if the achievement is not scheduled.</returns>
        public DateTime? GetScheduledTime(string achievementId)
        {
            lock (_state)
            {
                // Return as Local so existing UI binding semantics are preserved.
                return _schedules.TryGetValue(achievementId, out var schedule)
                    ? schedule.TimeUtc.ToLocalTime()
                    : null;
            }
        }

        /// <summary>
        /// Gets a copy of all currently scheduled achievements and their unlock times.
        /// </summary>
        /// <returns>A dictionary mapping achievement IDs to their scheduled unlock times (local time).</returns>
        public Dictionary<string, DateTime> GetAllScheduledAchievements()
        {
            lock (_state)
            {
                return _schedules.ToDictionary(kv => kv.Key, kv => kv.Value.TimeUtc.ToLocalTime());
            }
        }

        /// <summary>
        /// Notifies the service that stats have been reloaded from Steam.
        /// Updates the status message with information about active timers.
        /// </summary>
        public void NotifyStatsReloaded()
        {
            int count;
            DateTime nextUtc;
            lock (_state)
            {
                count = _schedules.Count;
                if (count == 0)
                    return;
                nextUtc = _schedules.Values.Min(s => s.TimeUtc);
            }

            double secondsToNext = Math.Max(0, (nextUtc - UtcNow).TotalSeconds);
            StatusUpdated?.Invoke($"Stats reloaded. {count} timer{(count != 1 ? "s" : "")} active, next in {secondsToNext:F0}s");
        }

        /// <summary>
        /// Updates the per-achievement state snapshot. Called by the UI whenever achievements are
        /// (re)loaded so the service can classify completionist achievements and run the write-time
        /// protection guard without reading UI-thread-owned data.
        /// </summary>
        /// <param name="states">
        /// The state of every achievement in the game, read inside
        /// <see cref="StatsBatchWriter.RunExclusive"/> together with this call so no commit can fall
        /// between the two. Achievements missing from it keep their last known state: one that could
        /// not be read this time must not stop counting as locked.
        /// </param>
        public void UpdateAchievementSnapshot(IEnumerable<AchievementState> states)
        {
            lock (_state)
            {
                foreach (var s in states)
                {
                    if (!string.IsNullOrEmpty(s.Id))
                        _snapshot[s.Id] = s;
                }
            }
        }

        /// <summary>
        /// Keeps the snapshot current with every commit, whether it came from here or from Store.
        /// </summary>
        private void OnAchievementsCommitted(IReadOnlyList<AchievementChange> changes)
        {
            lock (_state)
            {
                foreach (var change in changes)
                {
                    var known = _snapshot.GetValueOrDefault(change.Id, new AchievementState(change.Id, false, false, false));
                    _snapshot[change.Id] = known with { IsAchieved = change.Unlock };
                }
            }
        }

        private void CheckScheduledAchievements(object? state)
        {
            if (!CanCommit || Interlocked.CompareExchange(ref _inCallback, 1, 0) != 0)
                return;

            try
            {
                CommitDueSchedules(UtcNow);
            }
            catch (Exception ex)
            {
                AppLogger.LogDebug($"Error in CheckScheduledAchievements: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _inCallback, 0);
            }
        }

        private bool CanCommit => !_disposed && _schedulingEnabled;

        /// <summary>
        /// Commits everything that is due, one StoreStats per distinct scheduled time in ascending
        /// order, so the commit sequence matches the times the user set. A game's completionist
        /// ("unlock every achievement") achievement is always committed after every other due one.
        /// </summary>
        /// <remarks>
        /// The next group is looked up again after each commit, so pausing, cancelling, rescheduling
        /// and the results of earlier groups all take effect between two groups.
        /// </remarks>
        private void CommitDueSchedules(DateTime nowUtc)
        {
            while (CanCommit)
            {
                var group = TakeNextGroup(nowUtc, out var dropped, out string dropReason);

                foreach (var id in dropped)
                {
                    AppLogger.LogDebug($"Dropped scheduled unlock of {id}: {dropReason}");
                    ScheduleRemoved?.Invoke(id, dropReason);
                }

                if (group.Count == 0)
                    return;

                CommitGroup(group, nowUtc);
            }
        }

        /// <summary>
        /// Finds the schedules to commit next. Due completionists that protection forbids are removed
        /// and returned in <paramref name="dropped"/>.
        /// </summary>
        private Dictionary<string, Schedule> TakeNextGroup(DateTime nowUtc, out List<string> dropped, out string dropReason)
        {
            dropped = [];
            dropReason = string.Empty;

            lock (_state)
            {
                if (nowUtc < _retryAllAfterUtc)
                    return [];

                var due = _schedules.Where(kv => kv.Value.TimeUtc <= nowUtc).ToList();
                var others = due.Where(kv => !IsCompletionist(kv.Key)).ToList();

                // As long as another due achievement is waiting for a retry, completionists wait too:
                // they come last, and whether they are allowed at all is only known after it.
                var candidates = others.Count > 0 ? others : due;

                if (others.Count == 0 && due.Count > 0 && ProtectionEnabled)
                {
                    int stillLocked = CountAchievementsBlockingCompletionists();
                    if (stillLocked > 0)
                    {
                        dropped = due.Select(kv => kv.Key).ToList();
                        dropped.ForEach(id => _schedules.Remove(id));
                        dropReason = $"Completionist protection: skipped scheduled {string.Join(", ", dropped.Select(id => $"'{id}'"))}" +
                                     $" — {stillLocked} achievement(s) still locked";
                        return [];
                    }
                }

                var ready = candidates.Where(kv => kv.Value.NotBeforeUtc <= nowUtc).ToList();
                if (ready.Count == 0)
                    return [];

                var earliest = ready.Min(kv => kv.Value.TimeUtc);
                return ready.Where(kv => kv.Value.TimeUtc == earliest).ToDictionary(kv => kv.Key, kv => kv.Value);
            }
        }

        private bool IsCompletionist(string id) => _snapshot.TryGetValue(id, out var s) && s.IsCompletionist;

        /// <summary>
        /// Counts the locked achievements that make it too early for a due completionist. Protected
        /// ones are excluded because the tool can never toggle them. Other completionists are
        /// excluded only while they are scheduled themselves: two of them would otherwise block each
        /// other forever, but one nobody scheduled may really be an ordinary achievement whose text
        /// merely looks like a completionist's. The due ones are scheduled, so they never count.
        /// Caller must hold <c>_state</c>.
        /// </summary>
        private int CountAchievementsBlockingCompletionists() =>
            _snapshot.Values.Count(s =>
                !s.IsAchieved && !s.IsProtected && !(s.IsCompletionist && _schedules.ContainsKey(s.Id)));

        /// <summary>
        /// Writes one group and settles every schedule in it. Events are raised after all locks are
        /// released.
        /// </summary>
        private void CommitGroup(Dictionary<string, Schedule> group, DateTime nowUtc)
        {
            AppLogger.LogDebug($"Unlocking {string.Join(", ", group.Keys)} (scheduled for {group.Values.First().TimeUtc.ToLocalTime()})");

            var changes = group.Keys.Select(id => new AchievementChange(id, true)).ToList();
            var result = _writer.Write(changes, [], skipRejected: true, stillWanted: id => MayStillUnlock(id, group[id]));

            var failedIds = result.Succeeded ? result.Rejected : group.Keys.ToList();
            var givenUp = new List<string>();
            int attempt = 0;
            int retrying = 0;
            var delay = TimeSpan.Zero;

            lock (_state)
            {
                foreach (var change in result.Applied)
                {
                    // Only if untouched: a reschedule made while Steam was busy stays.
                    if (IsStillScheduled(change.Id, group[change.Id]))
                        _schedules.Remove(change.Id);
                }

                foreach (var id in failedIds.Where(id => IsStillScheduled(id, group[id])))
                {
                    var schedule = group[id];
                    schedule.Attempts++;
                    schedule.NotBeforeUtc = nowUtc + RetryDelay(schedule.Attempts);
                    attempt = Math.Max(attempt, schedule.Attempts);

                    if (schedule.Attempts >= MaxAttempts)
                    {
                        _schedules.Remove(id);
                        givenUp.Add(id);
                    }
                    else
                    {
                        retrying++;
                    }
                }

                if (failedIds.Count > 0)
                    delay = RetryDelay(Math.Max(1, attempt));
                if (!result.Succeeded)
                    _retryAllAfterUtc = nowUtc + delay;
            }

            foreach (var change in result.Applied)
                AchievementUnlocked?.Invoke(change.Id);

            int stored = result.Applied.Count - result.AlreadyInState;
            if (stored > 0)
                StatusUpdated?.Invoke($"Stored {stored} achievement unlock{(stored != 1 ? "s" : "")} to Steam at {nowUtc.ToLocalTime():HH:mm:ss.f}");
            else if (result.AlreadyInState > 0)
                StatusUpdated?.Invoke($"{result.AlreadyInState} scheduled achievement(s) were already unlocked");

            string reason = result.Failure ?? $"Steam refused {string.Join(", ", result.Rejected)}.";
            if (retrying > 0)
            {
                AppLogger.LogDebug($"Scheduled unlock failed (attempt {attempt}): {reason}");
                StatusUpdated?.Invoke(
                    $"{retrying} scheduled unlock(s) FAILED, retrying in {delay.TotalSeconds:F0}s (attempt {attempt} of {MaxAttempts}): {reason}");
            }

            // One text naming them all: each call replaces the status line.
            string givenUpReason = $"Scheduled unlock of {string.Join(", ", givenUp.Select(id => $"'{id}'"))}" +
                                   $" given up after {MaxAttempts} attempts; still LOCKED. {reason}";
            foreach (var id in givenUp)
                ScheduleRemoved?.Invoke(id, givenUpReason);
        }

        private static TimeSpan RetryDelay(int attempts)
        {
            var delay = TimeSpan.FromSeconds(5 * Math.Pow(2, attempts - 1));
            return delay < MaxRetryDelay ? delay : MaxRetryDelay;
        }

        /// <summary>
        /// Asked by the writer right before each unlock. Waiting for a running Store can take a
        /// while, and it may have locked an achievement again that a completionist depends on, so
        /// everything that led to this unlock is checked once more. One left out here stays scheduled
        /// and is looked at again in the next round.
        /// </summary>
        private bool MayStillUnlock(string id, Schedule schedule)
        {
            lock (_state)
            {
                return CanCommit && IsStillScheduled(id, schedule) &&
                       !(ProtectionEnabled && IsCompletionist(id) && CountAchievementsBlockingCompletionists() > 0);
            }
        }

        private bool IsStillScheduled(string id, Schedule schedule)
        {
            lock (_state)
            {
                return _schedules.TryGetValue(id, out var current) && ReferenceEquals(current, schedule);
            }
        }

        /// <summary>
        /// Stops the timer. Waits briefly for a running commit, so the caller can dispose the Steam
        /// client without a callback touching it mid-teardown.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            // Set first so a callback that is about to start, or to begin another group, stops.
            _disposed = true;

            try
            {
                // Unlike Dispose, DisposeAsync completes only once a running callback has returned.
                if (!_timer.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)))
                    AppLogger.LogDebug("AchievementTimerService: timed out waiting for the timer callback to finish");
            }
            catch (AggregateException ex)
            {
                AppLogger.LogDebug($"Error stopping the achievement timer: {ex.InnerException?.Message}");
            }

            _writer.AchievementsCommitted -= OnAchievementsCommitted;
            AppLogger.LogDebug("AchievementTimerService disposed");
        }
    }
}
