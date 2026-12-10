using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public enum HandshakeVerdict
{
    Admitted,
    FirstRefusal,
    Refused,
}

public sealed class WorkloadHandshakeRateLimiter(
    IWorkloadClock clock,
    IOptions<WorkloadGatewayOptions> options,
    ILogger<WorkloadHandshakeRateLimiter> logger) : IWorkloadHandshakeRateLimiter
{
    internal const string PolicyKey = "workload-handshake";
    internal const int MaxTrackedSources = 10_000;
    private readonly WorkloadGatewayOptions _options = options.Value;
    [SingleNodeState("Failed handshakes per source on this replica; the limit protects this replica's own token and crypto work.")]
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, DateTimeOffset ExpiresAt)> _expiryOrder = new();
    private readonly Lock _windowsGate = new();
    internal int TrackedSourceCount { get { lock (_windowsGate) return _windows.Count; } }

    private static string Partition(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "unknown";
        return IPAddress.TryParse(source.Trim(), out var address)
            ? ClientAddressKey.From(address)
            : source.Trim();
    }

    public async Task<bool> TryAcquireAsync(string? source, CancellationToken cancellationToken = default) =>
        await AcquireAsync(source, cancellationToken) == HandshakeVerdict.Admitted;

    public Task<HandshakeVerdict> AcquireAsync(string? source, CancellationToken cancellationToken = default)
    {
        var key = Partition(source);
        var now = clock.UtcNow;
        Window window;
        lock (_windowsGate)
        {
            EvictExpired(now);
            if (_windows.TryGetValue(key, out var existing) && existing.ExpiresAt > now)
            {
                window = existing with { Charges = existing.Charges + 1 };
            }
            else
            {
                if (existing is not null)
                {
                    _expiryOrder.Remove(existing.OrderNode);
                    _windows.Remove(key);
                }
                if (_windows.Count >= MaxTrackedSources) EvictSoonest();
                var expiresAt = now + _options.HandshakeRateLimitWindow;
                var node = _expiryOrder.AddLast((key, expiresAt));
                window = new Window(expiresAt, 1, 0, node);
            }
            _windows[key] = window;
        }

        var load = window.Charges - window.Refunds;
        if (load <= _options.HandshakeRateLimitPermits) return Task.FromResult(HandshakeVerdict.Admitted);
        logger.LogTrace("Workload handshake budget exhausted for a source partition.");
        return Task.FromResult(load == _options.HandshakeRateLimitPermits + 1 ? HandshakeVerdict.FirstRefusal : HandshakeVerdict.Refused);
    }

    public Task ReleaseAsync(string? source, CancellationToken cancellationToken = default)
    {
        var key = Partition(source);
        var now = clock.UtcNow;
        lock (_windowsGate)
        {
            if (_windows.TryGetValue(key, out var existing) && existing.ExpiresAt > now
                && existing.Refunds < existing.Charges)
            {
                if (existing.Refunds + 1 == existing.Charges)
                {
                    _expiryOrder.Remove(existing.OrderNode);
                    _windows.Remove(key);
                }
                else
                    _windows[key] = existing with { Refunds = existing.Refunds + 1 };
            }
        }
        return Task.CompletedTask;
    }

    private void EvictExpired(DateTimeOffset now)
    {
        while (_expiryOrder.First is { } first && first.Value.ExpiresAt <= now)
        {
            _expiryOrder.RemoveFirst();
            var oldest = first.Value;
            if (_windows.TryGetValue(oldest.Key, out var current) && current.OrderNode == first)
                _windows.Remove(oldest.Key);
        }
    }

    private void EvictSoonest()
    {
        while (_expiryOrder.First is { } first)
        {
            _expiryOrder.RemoveFirst();
            var oldest = first.Value;
            if (_windows.TryGetValue(oldest.Key, out var current) && current.OrderNode == first)
            {
                _windows.Remove(oldest.Key);
                return;
            }
        }
    }

    private sealed record Window(DateTimeOffset ExpiresAt, long Charges, long Refunds,
        LinkedListNode<(string Key, DateTimeOffset ExpiresAt)> OrderNode);
}
