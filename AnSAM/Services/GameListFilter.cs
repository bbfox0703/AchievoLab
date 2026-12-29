using System;
using System.Collections.Generic;

namespace AnSAM.Services
{
    /// <summary>
    /// Search in the game grid.
    /// </summary>
    internal static class GameListFilter
    {
        /// <summary>
        /// Checks whether a game matches the keyword by its shown title, English title or App ID.
        /// An empty keyword matches every game.
        /// </summary>
        public static bool Matches(string? title, string? englishTitle, int appId, string keyword)
        {
            return keyword.Length == 0
                || (title ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || (englishTitle ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || appId.ToString().Contains(keyword);
        }

        /// <summary>
        /// Makes <paramref name="visible"/> hold exactly <paramref name="wanted"/>, in that order,
        /// while leaving items that are already in place untouched so their tiles are not rebuilt.
        /// </summary>
        public static void Sync<T>(IList<T> visible, IEnumerable<T> wanted) where T : class
        {
            int index = 0;
            foreach (var item in wanted)
            {
                while (index < visible.Count && !ReferenceEquals(visible[index], item))
                {
                    visible.RemoveAt(index);
                }

                if (index >= visible.Count)
                {
                    visible.Add(item);
                }

                index++;
            }

            while (visible.Count > index)
            {
                visible.RemoveAt(visible.Count - 1);
            }
        }
    }
}
