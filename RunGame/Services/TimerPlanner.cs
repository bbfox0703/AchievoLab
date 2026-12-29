using System;
using System.Collections.Generic;
using System.Linq;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// Decides which ticked achievements a "Set Timer" applies to, and whether the chosen time fits
    /// the timers that already exist.
    /// </summary>
    public static class TimerPlanner
    {
        /// <summary>
        /// Picks the achievements to schedule. Pending timers keep their tick, so ticked rows that
        /// already have one are left alone as long as any ticked row has none. Only when every ticked
        /// row has a timer is it a deliberate change of their time.
        /// </summary>
        /// <param name="ticked">Locked achievements the user has ticked.</param>
        /// <param name="hasTimer">Whether an achievement already has a timer.</param>
        /// <param name="unchanged">Outputs how many ticked achievements keep their existing timer.</param>
        public static List<AchievementInfo> SelectForScheduling(
            IReadOnlyList<AchievementInfo> ticked, Func<AchievementInfo, bool> hasTimer, out int unchanged)
        {
            var unscheduled = ticked.Where(a => !hasTimer(a)).ToList();
            if (unscheduled.Count == 0)
            {
                unchanged = 0;
                return ticked.ToList();
            }

            unchanged = ticked.Count - unscheduled.Count;
            return unscheduled;
        }

        /// <summary>
        /// Checks that no completionist achievement would come due before another achievement.
        /// Equal times are fine: completionists are always committed last.
        /// </summary>
        /// <param name="allAchievements">Every achievement in the game.</param>
        /// <param name="batchIds">The achievements about to be scheduled.</param>
        /// <param name="unlockTime">The time chosen for them.</param>
        /// <param name="scheduledTime">The existing timer of an achievement, or null.</param>
        /// <returns>Why the time cannot be used, or null when it can.</returns>
        public static string? FindOrderConflict(
            IReadOnlyList<AchievementInfo> allAchievements,
            IReadOnlySet<string> batchIds,
            DateTime unlockTime,
            Func<string, DateTime?> scheduledTime)
        {
            // Compared as UTC, like the timer service does, so the hour a clock change repeats is
            // not ambiguous.
            var timed = new List<(AchievementInfo Achievement, DateTime Utc, bool InBatch)>();
            foreach (var achievement in allAchievements.Where(a => !a.IsAchieved && !a.IsProtected))
            {
                bool inBatch = batchIds.Contains(achievement.Id);
                var time = inBatch ? unlockTime : scheduledTime(achievement.Id);
                if (time.HasValue)
                    timed.Add((achievement, time.Value.ToUniversalTime(), inBatch));
            }

            if (timed.Count == 0)
                return null;

            var latest = timed.MaxBy(t => t.Utc);
            foreach (var completionist in timed.Where(t => AchievementCompletionDetector.IsUnlockAllAchievement(t.Achievement)))
            {
                // A conflict between two existing timers is not this batch's doing.
                var later = completionist.InBatch
                    ? latest
                    : timed.Where(t => t.InBatch).DefaultIfEmpty(completionist).MaxBy(t => t.Utc);

                if (later.Utc > completionist.Utc)
                {
                    return $"Completionist protection is ON. \"{completionist.Achievement.Id}\" would unlock at " +
                           $"{completionist.Utc.ToLocalTime():yyyy-MM-dd HH:mm:ss.f}, before \"{later.Achievement.Id}\" at " +
                           $"{later.Utc.ToLocalTime():yyyy-MM-dd HH:mm:ss.f}. It has to come last (the same time is fine). " +
                           "Nothing was scheduled.";
                }
            }

            return null;
        }
    }
}
