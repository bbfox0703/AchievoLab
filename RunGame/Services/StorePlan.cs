using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// What one press of Store will write, fixed before the user confirms it. The rows stay bound to
    /// the list and can change while the dialog is open or the write is running, so neither the
    /// confirmation text nor the write may go back to them.
    /// </summary>
    public sealed class StorePlan
    {
        /// <summary>Gets every change except completionist achievements.</summary>
        public IReadOnlyList<AchievementChange> Achievements { get; private init; } = [];

        /// <summary>
        /// Gets the changes to "unlock every achievement" achievements, which are committed last and
        /// on their own so their unlock is recorded after everything else.
        /// </summary>
        public IReadOnlyList<AchievementChange> Completionists { get; private init; } = [];

        /// <summary>Gets detached copies of the statistics to write.</summary>
        public IReadOnlyList<StatInfo> Statistics { get; private init; } = [];

        /// <summary>Gets why nothing can be stored, or null when there is something to confirm.</summary>
        public string? Refusal { get; private init; }

        /// <summary>Gets the text to confirm; it names every change in the plan.</summary>
        public string Confirmation { get; private init; } = string.Empty;

        /// <summary>
        /// Works out what Store would write.
        /// </summary>
        /// <param name="allAchievements">
        /// Every row, not just the visible ones, so a change staged before the filter was narrowed is
        /// still written. The confirmation says how many are hidden.
        /// </param>
        /// <param name="visibleAchievements">The rows the filter currently shows.</param>
        /// <param name="statistics">Every statistic row.</param>
        /// <param name="statisticsEnabled">Whether the user has opted in to editing statistics.</param>
        /// <param name="hasTimer">Whether an achievement is waiting for a scheduled unlock.</param>
        /// <param name="protectCompletionist">Whether completionist protection is on.</param>
        public static StorePlan Create(
            IReadOnlyList<AchievementInfo> allAchievements,
            IReadOnlyCollection<AchievementInfo> visibleAchievements,
            IReadOnlyCollection<StatInfo> statistics,
            bool statisticsEnabled,
            Func<AchievementInfo, bool> hasTimer,
            bool protectCompletionist)
        {
            var stats = new List<StatInfo>();
            if (statisticsEnabled)
            {
                // Checked even when the row does not count as modified: the box shows text that is
                // not the value behind it.
                var unreadable = statistics.FirstOrDefault(s => s.HasInvalidInput);
                if (unreadable != null)
                {
                    return Refuse($"Statistic '{unreadable.DisplayName}' ({unreadable.Id}) does not contain a valid number. " +
                                  "Correct it, or press Refresh to discard your edits. Nothing was stored.");
                }

                stats.AddRange(statistics.Where(s => s.IsModified && s.IsNotProtected).Select(s => s.Snapshot()));

                foreach (var stat in stats)
                {
                    var validation = GameStatsService.ValidateStatistic(stat);
                    if (!validation.IsValid)
                    {
                        return Refuse($"{validation.Message}\n\nNothing was stored.");
                    }
                }
            }

            var selected = allAchievements.Where(a => a.IsModified && !a.IsProtected).ToList();
            if (selected.Count == 0 && stats.Count == 0)
            {
                bool ignoredEdits = !statisticsEnabled && statistics.Any(s => s.IsModified);
                return Refuse(
                    "No changes to store. Tick an achievement to unlock it, untick one to lock it, or edit a statistic, then press Store." +
                    (ignoredEdits ? " Edited statistics are only stored while the box on the Statistics tab is ticked." : string.Empty));
            }

            // A scheduled achievement stays ticked until its timer fires. Leave those rows out rather
            // than refusing the whole batch, or one pending timer would block every other change.
            var waitingForTimer = selected.Where(hasTimer).ToList();
            selected.RemoveAll(waitingForTimer.Contains);
            if (selected.Count == 0 && stats.Count == 0)
            {
                return Refuse($"Cannot store changes for achievements with active timers: {Ids(waitingForTimer)}");
            }

            // Don't let a game's "unlock every achievement" achievement be unlocked before all of the
            // others are. A later DLC can add achievements, so the user can turn this guard off.
            var blocked = new List<AchievementInfo>();
            int stillLocked = 0;
            if (protectCompletionist)
            {
                var toWrite = new HashSet<AchievementInfo>(selected);
                blocked = AchievementCompletionDetector.FindUnsafeCompletionists(
                    allAchievements, selected,
                    a => AchievementCompletionDetector.WillBeUnlockedAfterStore(a, toWrite),
                    out stillLocked);
                selected.RemoveAll(blocked.Contains);

                if (selected.Count == 0 && stats.Count == 0)
                {
                    return Refuse(
                        $"Completionist protection is ON. \"{Ids(blocked)}\" " +
                        $"can only be stored once every other achievement is unlocked ({stillLocked} still locked). " +
                        "Unlock the rest first, or turn off the \"Protect Completionist\" button to override.");
                }
            }

            return new StorePlan
            {
                Achievements = ToChanges(selected.Where(a => !AchievementCompletionDetector.IsUnlockAllAchievement(a))),
                Completionists = ToChanges(selected.Where(AchievementCompletionDetector.IsUnlockAllAchievement)),
                Statistics = stats,
                Confirmation = BuildConfirmation(selected, visibleAchievements, stats, waitingForTimer, blocked, stillLocked),
            };
        }

        private static string BuildConfirmation(
            List<AchievementInfo> selected,
            IReadOnlyCollection<AchievementInfo> visible,
            List<StatInfo> stats,
            List<AchievementInfo> waitingForTimer,
            List<AchievementInfo> blocked,
            int stillLocked)
        {
            var toUnlock = selected.Where(a => a.DesiredAchieved).ToList();
            var toLock = selected.Where(a => !a.DesiredAchieved).ToList();

            var text = new StringBuilder("You are about to write these changes to Steam:\n");
            if (toUnlock.Count > 0)
                text.Append($"\n• {toUnlock.Count} locked achievement(s) will be UNLOCKED");
            if (toLock.Count > 0)
                text.Append($"\n• {toLock.Count} unlocked achievement(s) will be LOCKED (their unlock times are lost)");
            if (stats.Count > 0)
                text.Append($"\n• {stats.Count} statistic(s) will be CHANGED");
            text.Append("\n\nThis cannot be easily undone. Are you sure you want to continue?");

            var visibleSet = new HashSet<AchievementInfo>(visible);
            int hidden = selected.Count(a => !visibleSet.Contains(a));
            if (hidden > 0)
                text.Append($"\n\nNote: {hidden} of these achievements are not visible under the current filter or search.");

            if (stats.Count > 0)
                text.Append("\n\nNote: Steam may itself unlock achievements that depend on a changed statistic.");

            if (waitingForTimer.Count > 0)
            {
                text.Append($"\n\nNote: {waitingForTimer.Count} achievement(s) with an active timer ({Ids(waitingForTimer)}) " +
                            "will be SKIPPED — they are written when their timer fires. Cancel the timer to store them now.");
            }

            if (blocked.Count > 0)
            {
                text.Append($"\n\nNote: {blocked.Count} completionist achievement(s) ({Ids(blocked)}) will be SKIPPED — " +
                            $"every other achievement has to be unlocked first ({stillLocked} still locked). " +
                            "Turn off \"Protect Completionist\" to override.");
            }

            AppendList(text, "Unlock", toUnlock.Select(Describe));
            AppendList(text, "Lock", toLock.Select(Describe));
            AppendList(text, "Change statistics", stats.Select(Describe));
            return text.ToString();
        }

        private static void AppendList(StringBuilder text, string title, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            if (list.Count > 0)
                text.Append($"\n\n{title}:\n{string.Join("\n", list)}");
        }

        private static string Describe(AchievementInfo a) =>
            string.IsNullOrWhiteSpace(a.Name) ? a.Id : $"{a.Id}: {a.Name}";

        // Full precision, unlike OriginalValueDisplay: this is what gets written.
        private static string Describe(StatInfo stat) => stat switch
        {
            IntStatInfo i => $"{i.Id}: {i.OriginalValue} → {i.IntValue}",
            FloatStatInfo f => $"{f.Id}: {f.OriginalValue} → {f.FloatValue}",
            _ => stat.Id
        };

        private static string Ids(IEnumerable<AchievementInfo> achievements) =>
            string.Join(", ", achievements.Select(a => a.Id));

        private static List<AchievementChange> ToChanges(IEnumerable<AchievementInfo> achievements) =>
            achievements.Select(a => new AchievementChange(a.Id, a.DesiredAchieved)).ToList();

        private static StorePlan Refuse(string reason) => new() { Refusal = reason };
    }

    /// <summary>
    /// What a Store actually wrote.
    /// </summary>
    /// <param name="Achievements">Achievements that are now in the requested state.</param>
    /// <param name="StatisticsWritten">Number of statistics committed.</param>
    /// <param name="Failure">Why the Store stopped early, or null when all of the plan was written.</param>
    public sealed record StoreResult(
        IReadOnlyList<AchievementChange> Achievements, int StatisticsWritten, string? Failure);

    /// <summary>
    /// Writes a confirmed <see cref="StorePlan"/> to Steam.
    /// </summary>
    public static class StoreRunner
    {
        /// <summary>
        /// Commits the ordinary changes and statistics, then the completionists. Blocks on Steam, so
        /// call it from a background thread.
        /// </summary>
        public static StoreResult Execute(StorePlan plan, StatsBatchWriter writer)
        {
            var first = writer.Write(plan.Achievements, plan.Statistics);
            if (!first.Succeeded)
            {
                return new StoreResult([], 0, $"Store failed. {first.Failure}");
            }

            if (plan.Completionists.Count == 0)
            {
                return new StoreResult(first.Applied, first.StatisticsWritten, null);
            }

            var last = writer.Write(plan.Completionists, []);
            if (last.Succeeded)
            {
                return new StoreResult([.. first.Applied, .. last.Applied], first.StatisticsWritten, null);
            }

            string ids = string.Join(", ", plan.Completionists.Select(c => c.Id));
            string failure = first.Applied.Count + first.StatisticsWritten == 0
                ? $"Store failed. {last.Failure}"
                : $"Stored {first.Applied.Count} achievements and {first.StatisticsWritten} statistics, but NOT {ids}. {last.Failure}";
            return new StoreResult(first.Applied, first.StatisticsWritten, failure);
        }
    }
}
