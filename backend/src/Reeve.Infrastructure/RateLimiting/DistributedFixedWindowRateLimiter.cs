using System.Threading.RateLimiting;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.RateLimiting;

internal sealed class DistributedFixedWindowRateLimiter : RateLimiter
{
    private readonly IRateLimitStorage _storage;
    private readonly string _counterKey;
    private readonly int _permitLimit;
    private readonly TimeSpan _window;
    private readonly TimeProvider _timeProvider;
    private long _lastAcquireTimestamp;
    private int _acquiresInFlight;

    public DistributedFixedWindowRateLimiter(
        IRateLimitStorage storage,
        string counterKey,
        int permitLimit,
        TimeSpan window,
        ISystemClock clock,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(counterKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);

        _storage = storage;
        _counterKey = counterKey;
        _permitLimit = permitLimit;
        _window = window;
        _timeProvider = timeProvider;
        _lastAcquireTimestamp = timeProvider.GetTimestamp();
    }

    public override TimeSpan? IdleDuration =>
        Volatile.Read(ref _acquiresInFlight) > 0
            ? null
            : _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastAcquireTimestamp));

    public override RateLimiterStatistics? GetStatistics() => null;

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        if (permitCount > _permitLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(permitCount));
        }

        MarkUsed();
        return DeniedLease.WithRetryAfter(_window);
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(
        int permitCount,
        CancellationToken cancellationToken)
    {
        if (permitCount > _permitLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(permitCount));
        }

        if (permitCount <= 0)
        {
            return SuccessLease.Instance;
        }

        Interlocked.Increment(ref _acquiresInFlight);
        try
        {
            var result = await _storage
                .TryAcquireAsync(_counterKey, _permitLimit, _window, cancellationToken)
                .ConfigureAwait(false);

            return result.Allowed
                ? SuccessLease.Instance
                : DeniedLease.WithRetryAfter(result.RetryAfter);
        }
        finally
        {
            MarkUsed();
            Interlocked.Decrement(ref _acquiresInFlight);
        }
    }

    private void MarkUsed() => Interlocked.Exchange(ref _lastAcquireTimestamp, _timeProvider.GetTimestamp());

    private sealed class SuccessLease : RateLimitLease
    {
        public static readonly SuccessLease Instance = new();

        public override bool IsAcquired => true;
        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }
    }

    private sealed class DeniedLease : RateLimitLease
    {
        private readonly TimeSpan _retryAfter;

        private DeniedLease(TimeSpan retryAfter)
        {
            _retryAfter = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;
        }

        public static DeniedLease WithRetryAfter(TimeSpan retryAfter) => new(retryAfter);

        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => [MetadataName.RetryAfter.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            if (metadataName == MetadataName.RetryAfter.Name)
            {
                metadata = _retryAfter;
                return true;
            }

            metadata = null;
            return false;
        }
    }
}
