using System;
using System.Globalization;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using CommonUtilities;
using Microsoft.Extensions.Configuration;

namespace MyOwnGames.Services
{
    /// <summary>
    /// Configuration options for rate limiting Steam API requests.
    /// Controls both token bucket limits and jitter delays to prevent API throttling.
    /// </summary>
    public class RateLimiterOptions
    {
        /// <summary>
        /// Maximum number of Steam API calls allowed per minute.
        /// Default is 12 calls per minute (1 every 5 seconds).
        /// </summary>
        public int SteamMaxCallsPerMinute { get; set; } = 12;

        /// <summary>
        /// Minimum delay in seconds between Steam API calls (conservative lower bound).
        /// Default is 5.5 seconds. Combined with SteamJitterMaxSeconds to create randomized delays.
        /// </summary>
        public double SteamJitterMinSeconds { get; set; } = 5.5;

        /// <summary>
        /// Maximum delay in seconds between Steam API calls (conservative upper bound).
        /// Default is 8 seconds. Combined with SteamJitterMinSeconds to create randomized delays.
        /// </summary>
        public double SteamJitterMaxSeconds { get; set; } = 8;
    }

    /// <summary>
    /// Provides rate limiting for Steam API requests using token bucket algorithm with randomized jitter delays.
    /// Used for the Steam Web API and the Store API alike.
    /// Thread-safe and supports cancellation.
    /// </summary>
    /// <remarks>
    /// This service uses two-level throttling:
    /// 1. Token bucket: Controls maximum calls per minute (configurable via options)
    /// 2. Jitter delays: Adds randomized delays between calls to avoid burst patterns that trigger rate limiting
    ///
    /// The service enforces minimum 5-second delays for all calls to be conservative with Steam's undocumented limits.
    /// </remarks>
    public class RateLimiterService : IDisposable
    {
        /// <summary>
        /// Token bucket rate limiter for Steam API calls.
        /// Controls maximum calls per minute based on SteamMaxCallsPerMinute option.
        /// </summary>
        private readonly TokenBucketRateLimiter _steamLimiter;

        /// <summary>
        /// Minimum delay in seconds between Steam API calls (from configuration).
        /// Enforced to be at least 5.0 seconds to prevent rate limiting.
        /// </summary>
        private readonly double _steamMinDelaySeconds;

        /// <summary>
        /// Maximum delay in seconds between Steam API calls (from configuration).
        /// Combined with _steamMinDelaySeconds to create randomized jitter delays.
        /// </summary>
        private readonly double _steamMaxDelaySeconds;

        /// <summary>
        /// Semaphore to ensure only one Steam API call is processed at a time.
        /// Prevents race conditions when calculating delays based on _steamLastCall.
        /// </summary>
        private readonly SemaphoreSlim _steamSemaphore = new(1, 1);

        /// <summary>
        /// Timestamp of the last Steam API call.
        /// Used to calculate elapsed time and enforce minimum delays between calls.
        /// Null before the first call.
        /// </summary>
        private long? _steamLastCall;

        /// <summary>
        /// Clock and timer source for the delays between calls.
        /// </summary>
        private readonly TimeProvider _timeProvider;

        /// <summary>
        /// Longest accepted jitter setting. Far larger values overflow <see cref="Task.Delay(TimeSpan)"/>.
        /// </summary>
        private const double MaxJitterSeconds = 3600;

        /// <summary>
        /// Flag indicating whether this instance has been disposed.
        /// </summary>
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="RateLimiterService"/> with specified options.
        /// Enforces minimum 5-second delays and creates the token bucket rate limiter.
        /// </summary>
        /// <param name="options">Configuration options controlling rate limits and jitter delays.</param>
        /// <param name="timeProvider">Clock and timer source for the delays. Defaults to <see cref="TimeProvider.System"/>.</param>
        /// <remarks>
        /// This constructor:
        /// - Enforces minimum 5-second jitter delays
        /// - Ensures max jitter is at least as large as min jitter
        /// - Creates a token bucket limiter that is replenished every minute
        /// </remarks>
        public RateLimiterService(RateLimiterOptions options, TimeProvider? timeProvider = null)
        {
            _timeProvider = timeProvider ?? TimeProvider.System;

            options.SteamJitterMinSeconds = Math.Max(5.0, options.SteamJitterMinSeconds);
            if (options.SteamJitterMaxSeconds < options.SteamJitterMinSeconds)
            {
                options.SteamJitterMaxSeconds = options.SteamJitterMinSeconds;
            }

            _steamMinDelaySeconds = options.SteamJitterMinSeconds;
            _steamMaxDelaySeconds = options.SteamJitterMaxSeconds;

            _steamLimiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = options.SteamMaxCallsPerMinute,
                TokensPerPeriod = options.SteamMaxCallsPerMinute,
                ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                AutoReplenishment = true,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = options.SteamMaxCallsPerMinute
            });
        }

        /// <summary>
        /// Creates a new <see cref="RateLimiterService"/> by reading configuration from appsettings.json.
        /// Falls back to default values if configuration is missing or invalid.
        /// </summary>
        /// <returns>A new <see cref="RateLimiterService"/> instance configured from appsettings.json or defaults.</returns>
        /// <remarks>
        /// Configuration is read from the "RateLimiter" section in appsettings.json.
        /// Example configuration:
        /// <code>
        /// "RateLimiter": {
        ///   "SteamMaxCallsPerMinute": 12,
        ///   "SteamJitterMinSeconds": 5.5,
        ///   "SteamJitterMaxSeconds": 8.0
        /// }
        /// </code>
        /// If configuration fails to load, or for each value that is invalid, the defaults from
        /// <see cref="RateLimiterOptions"/> are used.
        /// </remarks>
        public static RateLimiterService FromAppSettings()
        {
            try
            {
                var config = new ConfigurationBuilder()
                    .AddJsonFile("appsettings.json", optional: true)
                    .AddEnvironmentVariables()
                    .Build();
                return new RateLimiterService(ReadOptions(config.GetSection("RateLimiter")));
            }
            catch (Exception ex)
            {
                AppLogger.LogWarning($"Could not read the rate limiter settings, using the defaults: {ex.Message}");
                return new RateLimiterService(new RateLimiterOptions());
            }
        }

        /// <summary>
        /// Reads the options from a configuration section, keeping the default for every value that
        /// is missing or that the limiter could not work with.
        /// </summary>
        internal static RateLimiterOptions ReadOptions(IConfiguration section)
        {
            var defaults = new RateLimiterOptions();
            return new RateLimiterOptions
            {
                SteamMaxCallsPerMinute = ReadCalls(nameof(RateLimiterOptions.SteamMaxCallsPerMinute), defaults.SteamMaxCallsPerMinute),
                SteamJitterMinSeconds = ReadSeconds(nameof(RateLimiterOptions.SteamJitterMinSeconds), defaults.SteamJitterMinSeconds),
                SteamJitterMaxSeconds = ReadSeconds(nameof(RateLimiterOptions.SteamJitterMaxSeconds), defaults.SteamJitterMaxSeconds)
            };

            int ReadCalls(string name, int fallback)
            {
                // TokenBucketRateLimiter throws for zero and below, which would fail every run.
                if (TryParseInt(section[name], out int value) && value > 0)
                    return value;

                LogIgnored(name, fallback);
                return fallback;
            }

            double ReadSeconds(string name, double fallback)
            {
                // "NaN" and "Infinity" parse as well.
                if (TryParseDouble(section[name], out double value) && double.IsFinite(value) && value <= MaxJitterSeconds)
                    return value;

                LogIgnored(name, fallback);
                return fallback;
            }

            void LogIgnored(string name, object fallback)
            {
                if (section[name] is { } text)
                {
                    AppLogger.LogWarning($"Ignored RateLimiter setting {name} = \"{text}\"; using {fallback}");
                }
            }
        }

        // appsettings.json is always invariant-formatted, so parse it that way. Under the current
        // culture "5.5" reads as 55 wherever '.' is the group separator (de-DE, es-ES, it-IT,
        // pt-BR, ...), which silently multiplies every Steam delay by ten.
        private static bool TryParseInt(string? value, out int result) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

        private static bool TryParseDouble(string? value, out double result) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

        /// <summary>
        /// Waits asynchronously before allowing a Steam API call to proceed.
        /// Enforces both the token bucket limit and randomized jitter delays.
        /// </summary>
        /// <param name="cancellationToken">Token to cancel the wait operation.</param>
        /// <returns>A task that completes when the rate limit allows the call to proceed.</returns>
        /// <exception cref="InvalidOperationException">Thrown if unable to acquire a rate limiter lease.</exception>
        /// <exception cref="OperationCanceledException">Thrown if the operation is cancelled.</exception>
        /// <remarks>
        /// This method:
        /// 1. Acquires a token from the token bucket (blocks until available)
        /// 2. Calculates a random jitter delay between _steamMinDelaySeconds and _steamMaxDelaySeconds
        /// 3. Waits for the remaining time since the last Steam call (if needed)
        /// 4. Updates the last Steam call timestamp
        ///
        /// Default configuration allows 12 calls/minute with 5.5-8 second jitter delays.
        /// The method is thread-safe via semaphore and ensures calls are properly spaced.
        /// </remarks>
        public async Task WaitSteamAsync(CancellationToken cancellationToken = default)
        {
            var lease = await _steamLimiter.AcquireAsync(1, cancellationToken);
            if (!lease.IsAcquired)
            {
                throw new InvalidOperationException("Unable to acquire rate limiter lease.");
            }

            await _steamSemaphore.WaitAsync(cancellationToken);
            try
            {
                if (_steamLastCall is { } lastCall)
                {
                    var jitterSeconds = _steamMinDelaySeconds + Random.Shared.NextDouble() * (_steamMaxDelaySeconds - _steamMinDelaySeconds);
                    var delay = TimeSpan.FromSeconds(jitterSeconds) - _timeProvider.GetElapsedTime(lastCall);
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, _timeProvider, cancellationToken);
                    }
                }
                _steamLastCall = _timeProvider.GetTimestamp();
            }
            finally
            {
                _steamSemaphore.Release();
                lease.Dispose();
            }
        }

        /// <summary>
        /// Releases all resources used by the <see cref="RateLimiterService"/>.
        /// Disposes the rate limiter and the semaphore.
        /// </summary>
        /// <remarks>
        /// This method is idempotent and can be called multiple times safely.
        /// After disposal, the service should not be used for further rate limiting.
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _steamLimiter.Dispose();
            _steamSemaphore.Dispose();
            _disposed = true;
        }
    }
}

