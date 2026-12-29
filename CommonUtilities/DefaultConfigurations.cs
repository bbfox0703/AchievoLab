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
  // Minimum jitter values below 5.0 are raised to 5.0, and a maximum below its minimum is raised to match it
  ""RateLimiter"": {
    // Maximum number of general API calls allowed per minute (default: 30)
    ""MaxCallsPerMinute"": 30,

    // Minimum random delay added between requests in seconds to avoid patterns (default: 1.5)
    ""JitterMinSeconds"": 1.5,

    // Maximum random delay added between requests in seconds (default: 3.0)
    ""JitterMaxSeconds"": 3.0,

    // Maximum number of Steam-specific API calls per minute - more conservative (default: 12)
    ""SteamMaxCallsPerMinute"": 12,

    // Minimum jitter for Steam API calls in seconds (default: 5.5)
    ""SteamJitterMinSeconds"": 5.5,

    // Maximum jitter for Steam API calls in seconds (default: 8.0)
    ""SteamJitterMaxSeconds"": 8.0
  }
}
";
    }
}
