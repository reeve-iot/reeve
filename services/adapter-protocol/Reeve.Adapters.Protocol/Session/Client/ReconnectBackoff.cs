namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>Exponential backoff with <b>full jitter</b> for gateway reconnection: the delay is drawn uniformly
/// from <c>[0, min(cap, base·2^attempt)]</c>, spreading a herd of sidecars reconnecting after a blip.</summary>
public sealed class ReconnectBackoff
{
    /// <summary>Default first-attempt ceiling; the contract says start at ~500 ms.</summary>
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Default maximum ceiling; the contract caps the climb at 30 s.</summary>
    public static readonly TimeSpan DefaultMaxDelay = TimeSpan.FromSeconds(30);

    private readonly double baseMs;
    private readonly double maxMs;
    private readonly Func<double> nextUnitSample;

    private int attempt;

    /// <summary>The sample source is injected so tests can pin the draw. Throws when the base delay is not
    /// positive or the cap is below it.</summary>
    public ReconnectBackoff(TimeSpan? baseDelay = null, TimeSpan? maxDelay = null, Func<double>? nextUnitSample = null)
    {
        var b = baseDelay ?? DefaultBaseDelay;
        var m = maxDelay ?? DefaultMaxDelay;
        if (b <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(baseDelay), b, "Base delay must be positive.");
        if (m < b)
            throw new ArgumentOutOfRangeException(nameof(maxDelay), m, "Max delay must be >= base delay.");

        baseMs = b.TotalMilliseconds;
        maxMs = m.TotalMilliseconds;
        this.nextUnitSample = nextUnitSample ?? Random.Shared.NextDouble;
    }

    /// <summary>The number of failed attempts recorded so far (the exponent for the next ceiling).</summary>
    public int Attempt => attempt;

    /// <summary>The deterministic ceiling for a zero-based <paramref name="attemptNumber"/>:
    /// <c>min(cap, base · 2^attemptNumber)</c>. The exponent is clamped so <c>2^n</c> cannot overflow.</summary>
    public TimeSpan CeilingFor(int attemptNumber)
    {
        if (attemptNumber < 0)
            throw new ArgumentOutOfRangeException(nameof(attemptNumber), attemptNumber, "Attempt must be non-negative.");

        var exponent = Math.Min(attemptNumber, 62);
        var scaled = baseMs * Math.Pow(2, exponent);
        var ceiling = double.IsFinite(scaled) ? Math.Min(scaled, maxMs) : maxMs;
        return TimeSpan.FromMilliseconds(ceiling);
    }

    /// <summary>The next backoff delay — a uniform draw from <c>[0, CeilingFor(currentAttempt)]</c> — advancing
    /// the attempt counter. Call once per failed connection attempt.</summary>
    public TimeSpan NextDelay()
    {
        var ceiling = CeilingFor(attempt);
        attempt++;
        var sample = nextUnitSample();
        sample = sample < 0 ? 0 : sample >= 1 ? Math.BitDecrement(1.0) : sample;
        return TimeSpan.FromMilliseconds(ceiling.TotalMilliseconds * sample);
    }

    /// <summary>Resets the attempt counter after a successful connect, so the next outage starts at the base ceiling.</summary>
    public void Reset() => attempt = 0;
}
