using System;

namespace AnSAM.Services
{
    /// <summary>
    /// The download pass a cover still needs after the cached covers are shown.
    /// </summary>
    public enum CoverPass
    {
        /// <summary>The target language cover is cached.</summary>
        None,

        /// <summary>Nothing is cached: download the target language, falling back to English.</summary>
        LoadMissing,

        /// <summary>A cached English cover is shown until the target language is downloaded.</summary>
        ReplaceEnglish
    }

    /// <summary>
    /// What to show for a game right away and which single later pass handles it.
    /// </summary>
    public readonly record struct CoverLoadPlan(string? CachedPath, CoverPass Pass)
    {
        /// <summary>
        /// Plans the cover of one game.
        /// </summary>
        /// <param name="language">The target language.</param>
        /// <param name="getCachedPath">Returns the cached cover for a language, or null.</param>
        public static CoverLoadPlan Create(string language, Func<string, string?> getCachedPath)
        {
            var target = getCachedPath(language);
            if (!string.IsNullOrEmpty(target))
                return new CoverLoadPlan(target, CoverPass.None);

            if (!string.Equals(language, "english", StringComparison.OrdinalIgnoreCase))
            {
                var english = getCachedPath("english");
                if (!string.IsNullOrEmpty(english))
                    return new CoverLoadPlan(english, CoverPass.ReplaceEnglish);
            }

            return new CoverLoadPlan(null, CoverPass.LoadMissing);
        }
    }
}
