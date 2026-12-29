using System.Collections.Generic;
using System.Linq;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// Ticks and edited statistics carried over when the rows are rebuilt without the user having
    /// asked to discard them (a language change).
    /// </summary>
    public sealed class StagedEdits
    {
        private readonly Dictionary<string, (bool Desired, bool Achieved)> _ticks = new();
        private readonly Dictionary<string, StatInfo> _statistics = new();

        /// <summary>
        /// Remembers what differs from a freshly loaded list.
        /// </summary>
        public static StagedEdits Capture(IEnumerable<AchievementInfo> achievements, IEnumerable<StatInfo> statistics)
        {
            var edits = new StagedEdits();

            // Rows with a timer are ticked again by a reload, so one the user has unticked counts as
            // an edit as well.
            foreach (var a in achievements.Where(a => a.IsModified || a.ScheduledUnlockTime.HasValue))
                edits._ticks[a.Id] = (a.DesiredAchieved, a.IsAchieved);

            // With unreadable text in the box, the value behind it is not what the user typed.
            foreach (var s in statistics.Where(s => s.IsModified && !s.HasInvalidInput))
                edits._statistics[s.Id] = s.Snapshot();

            return edits;
        }

        /// <summary>
        /// Applies the edits to rebuilt rows. An edit is dropped when Steam's state changed in the
        /// meantime: an old untick would otherwise turn into locking an achievement that has just
        /// been unlocked.
        /// </summary>
        public void ApplyTo(IEnumerable<AchievementInfo> achievements, IEnumerable<StatInfo> statistics)
        {
            foreach (var a in achievements)
            {
                if (_ticks.TryGetValue(a.Id, out var tick) && tick.Achieved == a.IsAchieved && !a.IsProtected)
                    a.DesiredAchieved = tick.Desired;
            }

            foreach (var s in statistics.Where(s => s.IsNotProtected))
            {
                if (!_statistics.TryGetValue(s.Id, out var edited))
                    continue;

                if (s is IntStatInfo i && edited is IntStatInfo oldInt && oldInt.OriginalValue == i.OriginalValue)
                    i.IntValue = oldInt.IntValue;
                else if (s is FloatStatInfo f && edited is FloatStatInfo oldFloat && oldFloat.OriginalValue.Equals(f.OriginalValue))
                    f.FloatValue = oldFloat.FloatValue;
            }
        }
    }
}
