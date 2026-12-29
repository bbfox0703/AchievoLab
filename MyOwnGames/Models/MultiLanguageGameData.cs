using System.Collections.Generic;

namespace MyOwnGames.Services
{
    /// <summary>
    /// Represents game data with multi-language support
    /// </summary>
    public class MultiLanguageGameData
    {
        public int AppId { get; set; }
        public int PlaytimeForever { get; set; }
        public string NameEn { get; set; } = "";
        public string IconUrl { get; set; } = "";
        
        /// <summary>
        /// Dictionary of localized names by language code
        /// Key: language code (e.g., "tchinese", "japanese")
        /// Value: localized game name
        /// </summary>
        public Dictionary<string, string> LocalizedNames { get; set; } = new();
    }
}
