using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class MutexTenure(string key, string replicaId, string token, long acquiredAt)
{
    private long lost;
    private long renewalRefused;
    private long disposeStarted;
    private long disposed;

    public string Key { get; } = key;

    public string ReplicaId { get; } = replicaId;

    public string Token { get; } = token;

    public long AcquiredAt { get; } = acquiredAt;

    public long? LostAt => Read(ref lost);

    public long? RenewalRefusedAt => Read(ref renewalRefused);

    public long? DisposeStartedAt => Read(ref disposeStarted);

    public long? DisposedAt => Read(ref disposed);

    internal void Lost() => Interlocked.CompareExchange(ref lost, Stopwatch.GetTimestamp(), 0);

    internal void RenewalRefused() => Interlocked.CompareExchange(ref renewalRefused, Stopwatch.GetTimestamp(), 0);

    internal void DisposeStarted() => Interlocked.CompareExchange(ref disposeStarted, Stopwatch.GetTimestamp(), 0);

    internal void Disposed() => Interlocked.CompareExchange(ref disposed, Stopwatch.GetTimestamp(), 0);

    private static long? Read(ref long at) => Interlocked.Read(ref at) is var value and not 0 ? value : null;
}

internal sealed class MutexJournal
{
    private readonly object sync = new();
    private readonly List<MutexTenure> tenures = [];

    internal IReadOnlyList<MutexTenure> Of(string key)
    {
        lock (sync)
        {
            return [.. tenures.Where(tenure => tenure.Key == key)];
        }
    }

    internal MutexTenure? NextOf(string key, long after, string? notOn = null) =>
        Of(key).FirstOrDefault(tenure => tenure.AcquiredAt > after && tenure.ReplicaId != notOn);

    internal void Install(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(IClusterMutexProvider) && !services[i].IsKeyedService)
            {
                services[i] = ServiceDescriptor.Singleton<IClusterMutexProvider>(provider => new JournaledMutexProvider(
                    ActivatorUtilities.CreateInstance<ClusterMutexProvider>(
                        provider, new RecordingSlots(provider.GetRequiredService<IClusterSlots>(), this)),
                    this,
                    provider.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!));
                return;
            }
        }

        throw new InvalidOperationException("The host registers no IClusterMutexProvider to record.");
    }

    private void RenewalRefused(string key, string id)
    {
        MutexTenure? tenure;
        lock (sync)
        {
            tenure = tenures.FirstOrDefault(entry => entry.Key == key && entry.Token == id);
        }

        tenure?.RenewalRefused();
    }

    internal MutexTenure Begin(IClusterMutex mutex, string replicaId)
    {
        var tenure = new MutexTenure(mutex.Key, replicaId, mutex.Token, Stopwatch.GetTimestamp());
        lock (sync)
        {
            tenures.Add(tenure);
        }

        mutex.Lost.UnsafeRegister(static state => ((MutexTenure)state!).Lost(), tenure);
        return tenure;
    }

    private sealed class JournaledMutexProvider(IClusterMutexProvider inner, MutexJournal journal, string replicaId) : IClusterMutexProvider
    {
        public async Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            var mutex = await inner.TryAcquireAsync(key, cancellationToken);
            return mutex is null ? null : new JournaledMutex(mutex, journal.Begin(mutex, replicaId));
        }
    }

    private sealed class RecordingSlots(IClusterSlots inner, MutexJournal journal) : IClusterSlots
    {
        public Task<SlotAcquireResult> AcquireAsync(string key, string id, int limit, TimeSpan ttl, CancellationToken cancellationToken = default) =>
            inner.AcquireAsync(key, id, limit, ttl, cancellationToken);

        public async Task<SlotRenewResult> RenewAsync(string key, string id, Guid token, TimeSpan ttl, CancellationToken cancellationToken = default)
        {
            var answer = await inner.RenewAsync(key, id, token, ttl, cancellationToken);
            if (answer is not (SlotRenewResult.Renewed or SlotRenewResult.Unknown))
            {
                journal.RenewalRefused(key, id);
            }

            return answer;
        }

        public Task<bool> ReleaseAsync(string key, string id, Guid? token, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(key, id, token, cancellationToken);
    }

    private sealed class JournaledMutex(IClusterMutex inner, MutexTenure tenure) : IClusterMutex
    {
        public string Key => inner.Key;

        public string Token => inner.Token;

        public CancellationToken Lost => inner.Lost;

        public TimeSpan RemainingValidity => inner.RemainingValidity;

        public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => inner.IsValidAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            tenure.DisposeStarted();
            try
            {
                await inner.DisposeAsync();
            }
            finally
            {
                tenure.Disposed();
            }
        }
    }
}
