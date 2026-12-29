using System;
using System.Collections.Generic;
using System.Linq;
using RunGame.Models;
using CommonUtilities;

namespace RunGame.Services
{
    /// <summary>
    /// One achievement and the state it should end up in.
    /// </summary>
    public readonly record struct AchievementChange(string Id, bool Unlock);

    /// <summary>
    /// Outcome of <see cref="StatsBatchWriter.Write"/>.
    /// </summary>
    /// <param name="Failure">Why nothing of the batch reached Steam, or null when it was committed.</param>
    /// <param name="Applied">Achievements that are now in the requested state.</param>
    /// <param name="AlreadyInState">How many of <paramref name="Applied"/> needed no write.</param>
    /// <param name="Rejected">Achievements Steam refused while the rest of the batch went ahead.</param>
    /// <param name="StatisticsWritten">Number of statistics committed.</param>
    public sealed record BatchWriteResult(
        string? Failure,
        IReadOnlyList<AchievementChange> Applied,
        int AlreadyInState,
        IReadOnlyList<string> Rejected,
        int StatisticsWritten)
    {
        public bool Succeeded => Failure == null;
    }

    /// <summary>
    /// Stages achievements and statistics in Steam's pending buffer and commits them as one unit.
    /// </summary>
    /// <remarks>
    /// The pending buffer is shared by everything in the process and outlives a failed batch: the
    /// next StoreStats from any source commits whatever is in it. So batches exclude each other, and
    /// a batch that fails is taken back out of the buffer before the next one may start.
    /// </remarks>
    public sealed class StatsBatchWriter
    {
        private readonly GameStatsService _gameStatsService;
        private readonly object _sync = new();

        // Changes of a failed batch that Steam would not take back. They must be gone before
        // anything else is committed.
        private readonly List<PendingUndo> _leftovers = new();

        /// <param name="Name">Id of the achievement or statistic.</param>
        /// <param name="Undo">Puts the previous value back; false if Steam refuses.</param>
        /// <param name="IsGone">Whether Steam no longer holds the abandoned value.</param>
        private readonly record struct PendingUndo(string Name, Func<bool> Undo, Func<bool?> IsGone);

        public StatsBatchWriter(GameStatsService gameStatsService)
        {
            _gameStatsService = gameStatsService;
        }

        /// <summary>
        /// Occurs after a commit, before the next batch or <see cref="RunExclusive"/> can start.
        /// Handlers run on the writing thread and must not wait for another thread.
        /// </summary>
        public event Action<IReadOnlyList<AchievementChange>>? AchievementsCommitted;

        /// <summary>
        /// Runs <paramref name="action"/> while no batch is half-written, so what it reads from Steam
        /// is committed state and not another batch's pending change.
        /// </summary>
        public void RunExclusive(Action action)
        {
            lock (_sync)
            {
                action();
            }
        }

        /// <summary>
        /// Writes a batch with a single StoreStats. When it fails, nothing of it is left pending.
        /// </summary>
        /// <param name="achievements">Target states.</param>
        /// <param name="statistics">Detached copies of edited statistics.</param>
        /// <param name="skipRejected">
        /// True to go on without an achievement Steam refuses; false to abandon the whole batch.
        /// </param>
        /// <param name="stillWanted">
        /// Asked right before each achievement is written; false leaves that one out.
        /// </param>
        public BatchWriteResult Write(
            IReadOnlyList<AchievementChange> achievements,
            IReadOnlyList<StatInfo> statistics,
            bool skipRejected = false,
            Func<string, bool>? stillWanted = null)
        {
            lock (_sync)
            {
                if (!TakeBackLeftovers(isRetry: true))
                {
                    return Failed(
                        "Steam still holds a change from an earlier failed attempt " +
                        $"({string.Join(", ", _leftovers.Select(l => l.Name))}) and will not take it back. " +
                        "Nothing was written. Restart RunGame before trying again.");
                }

                var undo = new List<PendingUndo>();
                var applied = new List<AchievementChange>();
                var rejected = new List<string>();
                int alreadyInState = 0;
                string? failure = null;

                try
                {
                    foreach (var change in achievements)
                    {
                        if (stillWanted != null && !stillWanted(change.Id))
                        {
                            continue;
                        }

                        // The live state, not the one shown in the list: the game may have changed it
                        // since the last reload, and undoing must never lock something it unlocked.
                        bool known = _gameStatsService.TryGetAchievementState(change.Id, out bool current);
                        if (known && current == change.Unlock)
                        {
                            applied.Add(change);
                            alreadyInState++;
                            continue;
                        }

                        if (!known || !_gameStatsService.SetAchievement(change.Id, change.Unlock))
                        {
                            AppLogger.LogDebug($"Steam refused {change.Id} = {change.Unlock} (state readable: {known})");
                            rejected.Add(change.Id);
                            if (!skipRejected)
                            {
                                failure = $"Steam refused to change achievement '{change.Id}'. Nothing in this step was written.";
                                break;
                            }
                            continue;
                        }

                        // Tells this pending unlock apart from a real one the game makes later.
                        uint? stagedTime = _gameStatsService.TryGetAchievementState(change.Id, out _, out uint time) ? time : null;
                        undo.Add(new PendingUndo(
                            change.Id,
                            Undo: () => _gameStatsService.SetAchievement(change.Id, current),
                            IsGone: () => IsAchievementChangeGone(change, stagedTime)));
                        applied.Add(change);
                    }

                    if (failure == null)
                    {
                        failure = StageStatistics(statistics, undo);
                    }

                    if (failure == null && undo.Count > 0 && !_gameStatsService.StoreStats())
                    {
                        failure = "Steam did not accept the changes (StoreStats failed). Nothing in this step was written.";
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogDebug($"Error writing batch: {ex.GetType().Name}: {ex.Message}");
                    failure = $"Writing to Steam failed: {ex.Message}";
                }

                if (failure != null)
                {
                    AppLogger.LogDebug($"Batch failed, taking back {undo.Count} pending change(s): {failure}");
                    // Newest first, so a value written twice ends at its first original.
                    undo.Reverse();
                    _leftovers.AddRange(undo);
                    TakeBackLeftovers(isRetry: false);
                    return Failed(failure);
                }

                if (applied.Count > 0)
                {
                    AchievementsCommitted?.Invoke(applied);
                }

                return new BatchWriteResult(null, applied, alreadyInState, rejected, statistics.Count);
            }
        }

        /// <summary>
        /// Whether Steam no longer holds an abandoned achievement change; null if that cannot be told.
        /// </summary>
        private bool? IsAchievementChangeGone(AchievementChange change, uint? stagedTime)
        {
            if (!_gameStatsService.TryGetAchievementState(change.Id, out bool now, out uint time))
                return null;
            if (now != change.Unlock)
                return true;
            if (!change.Unlock)
                return false;

            // Still unlocked: with another unlock time it is the game's own unlock, and taking that
            // back would lose it for good.
            return stagedTime is null ? null : time != stagedTime;
        }

        private string? StageStatistics(IReadOnlyList<StatInfo> statistics, List<PendingUndo> undo)
        {
            foreach (var stat in statistics)
            {
                // Its original value is what the user confirmed as the old one and what an undo
                // would put back, so it has to be what Steam holds.
                if (!_gameStatsService.IsOriginalValueCurrent(stat))
                {
                    return $"Statistic '{stat.DisplayName}' ({stat.Id}) has changed in Steam since it was loaded. " +
                           "Nothing in this step was written. Check the new value and try again.";
                }

                if (!_gameStatsService.SetStatistic(stat))
                {
                    var validation = GameStatsService.ValidateStatistic(stat);
                    return validation.IsValid
                        ? $"Steam refused the new value of statistic '{stat.DisplayName}' ({stat.Id}). Nothing in this step was written."
                        : validation.Message;
                }

                undo.Add(new PendingUndo(
                    stat.Id,
                    Undo: () => _gameStatsService.RevertStatistic(stat),
                    IsGone: () => _gameStatsService.HasOtherValue(stat)));
            }

            return null;
        }

        private bool TakeBackLeftovers(bool isRetry)
        {
            _leftovers.RemoveAll(leftover =>
            {
                try
                {
                    // By the time of a retry, a reload may have dropped the change and the game may
                    // have moved on. Writing the old value then would destroy real progress.
                    bool? gone = isRetry ? leftover.IsGone() : false;
                    if (gone == true || (gone == false && leftover.Undo()))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogDebug($"Error taking back {leftover.Name}: {ex.Message}");
                }

                AppLogger.LogWarning($"Could not take back the pending change of {leftover.Name}");
                return false;
            });

            return _leftovers.Count == 0;
        }

        private static BatchWriteResult Failed(string reason) => new(reason, [], 0, [], 0);
    }
}
