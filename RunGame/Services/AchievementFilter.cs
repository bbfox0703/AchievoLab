using System;
using RunGame.Models;

namespace RunGame.Services
{
    /// <summary>
    /// Decides which achievements the list shows for the search text and the lock-state toggles.
    /// </summary>
    public static class AchievementFilter
    {
        /// <param name="achievement">The row to check.</param>
        /// <param name="searchText">Looked for in both names, both descriptions and the id; empty matches all.</param>
        /// <param name="lockedOnly">Show locked achievements.</param>
        /// <param name="unlockedOnly">Show unlocked achievements. With neither or both toggles, all are shown.</param>
        public static bool Matches(AchievementInfo achievement, string searchText, bool lockedOnly, bool unlockedOnly)
        {
            bool Contains(string? text) =>
                !string.IsNullOrEmpty(text) && text.Contains(searchText, StringComparison.OrdinalIgnoreCase);

            bool matchesSearch = searchText.Length == 0 ||
                Contains(achievement.Name) ||
                Contains(achievement.Description) ||
                Contains(achievement.EnglishName) ||
                Contains(achievement.EnglishDescription) ||
                Contains(achievement.Id);

            return matchesSearch &&
                (lockedOnly == unlockedOnly || (achievement.IsAchieved ? unlockedOnly : lockedOnly));
        }
    }
}
