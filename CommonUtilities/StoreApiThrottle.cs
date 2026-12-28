using System;
using System.Threading;
using System.Threading.Tasks;

namespace CommonUtilities
{
    /// <summary>
    /// Paces Steam Store appdetails calls and stops them for a while once the Store refuses one.
    /// </summary>
    /// <remarks>
    /// The Store limits appdetails per client, not per caller, so every caller in a process should
    /// share one instance (<see cref="Shared"/>). The interval only smooths bursts and stays well
    /// below the image download rate; the real protection is the block after a 429 or 403.
    /// </remarks>
    public sealed class StoreApiThrottle
    {
        private static readonly TimeSpan DefaultMinInterval = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan MinBlock = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MaxBlock = TimeSpan.FromHours(1);

        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _minInterval;
        private readonly object _lock = new();

        // Elapsed times since construction rather than wall-clock times, so that a clock change
        // cannot leave the Store blocked for hours.
        private readonly long _origin;
        private TimeSpan _nextCall;
        private TimeSpan _blockedUntil;

        /// <summary>
        /// Gets the instance shared by everything in this process that calls the Store.
        /// </summary>
        public static StoreApiThrottle Shared { get; } = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="StoreApiThrottle"/> class.
        /// </summary>
        /// <param name="minInterval">Minimum time between two calls (default: 250 ms).</param>
        /// <param name="timeProvider">Clock and timer source. Defaults to <see cref="TimeProvider.System"/>.</param>
        public StoreApiThrottle(TimeSpan? minInterval = null, TimeProvider? timeProvider = null)
        {
            _minInterval = minInterval ?? DefaultMinInterval;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _origin = _timeProvider.GetTimestamp();
        }

        /// <summary>
        /// Gets whether calls are currently held back because the Store refused an earlier one.
        /// </summary>
        public bool IsBlocked
        {
            get
            {
                lock (_lock)
                {
                    return Now < _blockedUntil;
                }
            }
        }

        private TimeSpan Now => _timeProvider.GetElapsedTime(_origin);

        /// <summary>
        /// Waits for the caller's turn.
        /// </summary>
        /// <returns>True when the call may be sent; false when the Store is blocked and it must not be.</returns>
        public async Task<bool> WaitAsync(CancellationToken cancellationToken)
        {
            TimeSpan delay;
            lock (_lock)
            {
                var now = Now;
                if (now < _blockedUntil)
                {
                    return false;
                }

                var slot = _nextCall > now ? _nextCall : now;
                _nextCall = slot + _minInterval;
                delay = slot - now;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            // A call that was already in flight may have been refused while this one waited.
            return !IsBlocked;
        }

        /// <summary>
        /// Reports that the Store answered 429 or 403, which blocks further calls for at least five minutes.
        /// </summary>
        /// <param name="retryAfter">The server's Retry-After, honoured up to one hour.</param>
        public void ReportRefused(TimeSpan? retryAfter = null)
        {
            var block = retryAfter > MinBlock ? retryAfter.Value : MinBlock;
            if (block > MaxBlock)
            {
                block = MaxBlock;
            }

            lock (_lock)
            {
                var until = Now + block;
                if (until > _blockedUntil)
                {
                    _blockedUntil = until;
                }
            }

            AppLogger.LogDebug($"Steam Store API refused a call; not calling it for {block.TotalMinutes:F0} minutes");
        }
    }
}
