namespace CommonUtilities
{
    /// <summary>
    /// Contains the default configuration template written when an application's
    /// appsettings.json is missing or unreadable as JSON.
    /// </summary>
    public static class DefaultConfigurations
    {
        /// <summary>
        /// Default configuration for MyOwnGames, the only application that reads one.
        /// Keep identical to MyOwnGames/appsettings.json.
        /// </summary>
        public const string MyOwnGames = @"{
  // Steam Web API Rate Limiting Configuration
  // Controls how frequently the application can call Steam APIs to prevent rate limiting (HTTP 429)
  // A minimum delay below 5.0 is raised to 5.0, and a maximum below its minimum is raised to match it
  ""RateLimiter"": {
    // Maximum number of Steam API calls per minute (default: 12)
    ""SteamMaxCallsPerMinute"": 12,

    // Minimum random delay between two calls in seconds (default: 5.5)
    ""SteamJitterMinSeconds"": 5.5,

    // Maximum random delay between two calls in seconds (default: 8.0)
    ""SteamJitterMaxSeconds"": 8.0
  }
}
";
    }
}
