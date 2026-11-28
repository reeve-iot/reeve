using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Cluster.Redis;
using Reeve.Infrastructure.Cluster;
using StackExchange.Redis;

namespace Reeve.Tests.Shared;

public sealed class WindowClaimRig : IDisposable
{
    private readonly MeterFactory _meters = new();
    private readonly MeterListener _listener = new();
    private readonly List<string> _errorUses = [];

    public WindowClaimRig(IRedisClaims claims)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "reeve_window_claim_errors_total" && _meters.Owns(instrument.Meter))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (_errorUses)
            {
                _errorUses.Add((string)tags[0].Value!);
            }
        });
        _listener.Start();
        Metrics = new DomainMetrics(_meters);
        Logger = new CapturingLogger();
        Claim = new WindowClaim(claims, Metrics, Logger);
    }

    public WindowClaim Claim { get; }

    public static WindowClaim FirstWins() =>
        new(new FakeRedisClaims(), new DomainMetrics(new MeterFactory()), NullLogger<WindowClaim>.Instance);

    public HolderWindowClaim Holder(IConnectionMultiplexer redis) =>
        new(new Lazy<IConnectionMultiplexer>(() => redis), Metrics, NullLogger<HolderWindowClaim>.Instance);

    public HolderWindowClaim UnreachableHolder() => new(
        new Lazy<IConnectionMultiplexer>(() => throw new InvalidOperationException("This rig has no Redis.")),
        Metrics, NullLogger<HolderWindowClaim>.Instance);

    public DomainMetrics Metrics { get; }

    public CapturingLogger Logger { get; }

    public IReadOnlyList<string> ErrorUses
    {
        get
        {
            lock (_errorUses)
            {
                return [.. _errorUses];
            }
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        Metrics.Dispose();
        _meters.Dispose();
    }

    public sealed class CapturingLogger : ILogger<WindowClaim>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return [.. _warnings];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (_warnings)
                {
                    _warnings.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class MeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _created.Add(meter);
            return meter;
        }

        public bool Owns(Meter meter) => _created.Contains(meter);

        public void Dispose()
        {
            foreach (var meter in _created)
            {
                meter.Dispose();
            }
        }
    }
}
