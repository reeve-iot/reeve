using System.Diagnostics.Metrics;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryServicePersistenceTests
{
    private const int TtlMinutes = 120;

    private sealed class MutableClock(DateTimeOffset start) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = start;
    }

    private sealed class ScriptedProvider : IDiscoveryProvider
    {
        public string ProviderType => "test";
        public List<DiscoveredCandidate> Candidates { get; } = [];

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(Candidates.ToList());
    }

    private sealed class CountingBackend(IObjectStorageBackend inner) : IObjectStorageBackend
    {
        public int Writes { get; set; }
        public string Name => inner.Name;
        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;
        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => inner.GetMetadataAsync(ns, key, ct);
        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) => inner.OpenReadAsync(ns, key, ct);
        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            Writes++;
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Saves { get; set; }
        public string? FailWhileTracking { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves++;
            if (FailWhileTracking is not null && eventData.Context!.ChangeTracker.Entries<CandidateEntity>()
                    .Any(e => e.State == EntityState.Added && e.Entity.Identifier == FailWhileTracking))
            {
                throw new DbUpdateException("simulated unique violation");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ErrorLog : ILogger<DiscoveryService>
    {
        public List<Exception> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && exception is not null) Errors.Add(exception);
        }
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters) meter.Dispose();
        }
    }

    private sealed class Rig
    {
        public required DiscoveryService Service { get; init; }
        public required ScriptedProvider Provider { get; init; }
        public required MutableClock Clock { get; init; }
        public required CountingBackend Backend { get; init; }
        public required InMemoryObjectStorageBackend Store { get; init; }
        public required SaveCounter Saves { get; init; }
        public required IAuditWriter Audit { get; init; }
        public required ErrorLog Log { get; init; }
        public required IServiceProvider Services { get; init; }

        public Task ScanAsync() => Service.RunScanAsync(actorUserId: null, CancellationToken.None);

        public int DetectedAudits => Audit.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync)
                && ((AuditEntry)c.GetArguments()[0]!).Action == "discovery.candidate.detected");

        public async Task<CandidateEntity> RowAsync(string identifier)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.DiscoveredCandidates.AsNoTracking().SingleAsync(c => c.Identifier == identifier);
        }

        public async Task<int> CountRowsAsync(string identifier)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await db.DiscoveredCandidates.AsNoTracking().CountAsync(c => c.Identifier == identifier);
        }

        public async Task DeleteRowsAsync()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DiscoveredCandidates.RemoveRange(db.DiscoveredCandidates);
            await db.SaveChangesAsync();
        }

        public byte[]? StoredMetadata(string identifier) =>
            Store.OpenReadAsync("core:discovery", CandidateEntity.MetadataKey("test", identifier), CancellationToken.None)
                .GetAwaiter().GetResult() is { } stream ? ReadAll(stream) : null;

        private static byte[] ReadAll(Stream stream)
        {
            using var ms = new MemoryStream();
            using (stream) stream.CopyTo(ms);
            return ms.ToArray();
        }
    }

    private static Rig BuildRig(DateTimeOffset start, int ttlMinutes = TtlMinutes)
    {
        var clock = new MutableClock(start);
        var store = new InMemoryObjectStorageBackend();
        var backend = new CountingBackend(store);
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var saves = new SaveCounter();
        var audit = Substitute.For<IAuditWriter>();
        var dbName = Guid.NewGuid().ToString("N");

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase(dbName).AddInterceptors(saves));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(audit);
        services.AddSingleton<IObjectStorageProvider>(provider);
        var sp = services.BuildServiceProvider();

        var scripted = new ScriptedProvider();
        var log = new ErrorLog();
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetDiscoveryProviders().Returns(Array.Empty<IDiscoveryProvider>());

        var service = new DiscoveryService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            [scripted],
            registry,
            instanceManager,
            Options.Create(new DiscoveryOptions { CandidateTtlMinutes = ttlMinutes }),
            new DomainMetrics(new NoOpMeterFactory()),
            Substitute.For<ISafeModeState>(),
            clock,
            log);

        return new Rig
        {
            Service = service, Provider = scripted, Clock = clock, Backend = backend, Store = store,
            Saves = saves, Audit = audit, Log = log, Services = sp,
        };
    }

    private static DiscoveredCandidate Candidate(
        string identifier, string host = "10.0.0.5", string? suggested = null, string? txt = null)
    {
        var metadata = new Dictionary<string, object?> { ["host"] = host, ["port"] = 8080 };
        if (txt is not null) metadata["txt"] = txt;
        return new DiscoveredCandidate("test", identifier, suggested, metadata);
    }

    private static readonly DateTimeOffset Start = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task First_scan_persists_a_new_candidate_with_one_put_one_save_and_ttl_expiry()
    {
        var start = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
        var rig = BuildRig(start);
        rig.Provider.Candidates.Add(Candidate("a"));

        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(1);
        rig.Saves.Saves.Should().Be(1);
        var row = await rig.RowAsync("a");
        row.FirstSeenUtc.Should().Be(start);
        row.ExpiresAtUtc.Should().Be(start.AddMinutes(TtlMinutes));
    }

    [Fact]
    public async Task Unchanged_second_scan_does_no_object_storage_put_and_no_entity_save()
    {
        var rig = BuildRig(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();
        rig.Backend.Writes = 0;
        rig.Saves.Saves = 0;

        rig.Clock.UtcNow = rig.Clock.UtcNow.AddMinutes(5);
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(0, "an unchanged candidate must not rewrite its metadata object");
        rig.Saves.Saves.Should().Be(0, "an unchanged candidate must not go through a full tracked SaveChanges");
    }

    [Fact]
    public async Task Unchanged_scan_ignores_metadata_keys_outside_the_allowlist()
    {
        var rig = BuildRig(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        rig.Provider.Candidates.Add(Candidate("a", txt: "first"));
        await rig.ScanAsync();
        rig.Backend.Writes = 0;

        rig.Provider.Candidates[0] = Candidate("a", txt: "second");
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(0, "only allowlisted metadata is persisted, so a TXT change is not a change");
    }

    [Fact]
    public async Task Changed_metadata_writes_exactly_once_and_then_settles()
    {
        var rig = BuildRig(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        rig.Provider.Candidates.Add(Candidate("a", host: "10.0.0.5"));
        await rig.ScanAsync();
        rig.Backend.Writes = 0;
        rig.Saves.Saves = 0;

        rig.Provider.Candidates[0] = Candidate("a", host: "10.0.0.9");
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(1);
        Encoding.UTF8.GetString(rig.StoredMetadata("a")!).Should().Contain("10.0.0.9");
        rig.Saves.Saves.Should().Be(0, "a change to an existing candidate is a metadata put plus the set-based refresh");

        await rig.ScanAsync();
        rig.Backend.Writes.Should().Be(1, "the changed metadata is the new baseline, so the next identical scan writes nothing");
    }

    [Fact]
    public async Task Changed_suggested_plugin_type_alone_does_not_rewrite_the_metadata_object()
    {
        var rig = BuildRig(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        rig.Provider.Candidates.Add(Candidate("a", suggested: null));
        await rig.ScanAsync();
        rig.Backend.Writes = 0;

        rig.Provider.Candidates[0] = Candidate("a", suggested: "acme.plugin");
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(0, "the suggested type is a column, not part of the stored metadata");
    }

    [Fact]
    public async Task Candidate_whose_metadata_object_is_missing_is_rewritten()
    {
        var rig = BuildRig(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();
        await rig.Store.DeleteAsync("core:discovery", CandidateEntity.MetadataKey("test", "a"), CancellationToken.None);
        rig.Backend.Writes = 0;

        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(1, "an unchanged row with no stored metadata must be healed, not skipped");
        rig.StoredMetadata("a").Should().NotBeNull();
    }

    [Fact]
    public async Task Candidate_not_seen_again_keeps_the_expiry_it_was_given()
    {
        var start = new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
        var rig = BuildRig(start, ttlMinutes: 17);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        rig.Provider.Candidates[0] = Candidate("b");
        rig.Clock.UtcNow = start.AddMinutes(10);
        await rig.ScanAsync();

        var unseen = await rig.RowAsync("a");
        unseen.LastSeenUtc.Should().Be(start);
        unseen.ExpiresAtUtc.Should().Be(start.AddMinutes(17));
        (await rig.RowAsync("b")).ExpiresAtUtc.Should().Be(start.AddMinutes(27));
    }

    [Fact]
    public async Task Audit_fires_once_per_new_identity_and_not_on_each_scan()
    {
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(Candidate("a"));

        await rig.ScanAsync();
        await rig.ScanAsync();
        await rig.ScanAsync();
        rig.DetectedAudits.Should().Be(1);

        rig.Provider.Candidates.Add(Candidate("b"));
        await rig.ScanAsync();
        rig.DetectedAudits.Should().Be(2, "a second identity gets its own event");
    }

    [Fact]
    public async Task Audit_is_not_repeated_for_an_identity_recreated_within_the_audit_interval()
    {
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        await rig.DeleteRowsAsync();
        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.ScanAsync();

        rig.DetectedAudits.Should().Be(1);
    }

    [Fact]
    public async Task Audit_is_repeated_for_an_identity_recreated_after_the_audit_interval()
    {
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        await rig.DeleteRowsAsync();
        rig.Clock.UtcNow = Start.AddMinutes(70);
        await rig.ScanAsync();

        rig.DetectedAudits.Should().Be(2, "70 minutes exceeds the 1 hour audit interval while the entry is still retained");
    }

    [Fact]
    public async Task Audit_map_forgets_an_identity_once_it_is_older_than_the_ttl()
    {
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();
        rig.Service.AuditMapCount.Should().Be(1);

        rig.Provider.Candidates.Clear();
        rig.Clock.UtcNow = Start.AddMinutes(TtlMinutes + 1);
        await rig.ScanAsync();

        rig.Service.AuditMapCount.Should().Be(0);
    }

    [Fact]
    public async Task Audit_map_keeps_an_identity_for_the_longer_of_the_ttl_and_the_audit_interval()
    {
        var rig = BuildRig(Start, ttlMinutes: TtlMinutes);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        rig.Provider.Candidates.Clear();
        rig.Clock.UtcNow = Start.AddMinutes(90);
        await rig.ScanAsync();

        rig.Service.AuditMapCount.Should().Be(1, "90 minutes is inside the 120 minute TTL, so the entry is still remembered");
    }

    [Fact]
    public async Task Audit_map_retention_never_drops_below_the_audit_interval_for_a_short_ttl()
    {
        var rig = BuildRig(Start, ttlMinutes: 5);
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        rig.Provider.Candidates.Clear();
        rig.Clock.UtcNow = Start.AddMinutes(30);
        await rig.ScanAsync();

        rig.Service.AuditMapCount.Should().Be(1, "a 5 minute TTL must not shorten the 1 hour audit rate limit");
    }

    [Fact]
    public async Task Metadata_keys_in_a_different_order_are_not_a_change()
    {
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(new DiscoveredCandidate("test", "a", null,
            new Dictionary<string, object?> { ["host"] = "10.0.0.5", ["port"] = 8080, ["name"] = "lamp" }));
        await rig.ScanAsync();
        var first = rig.StoredMetadata("a");
        rig.Backend.Writes = 0;

        rig.Provider.Candidates[0] = new DiscoveredCandidate("test", "a", null,
            new Dictionary<string, object?> { ["name"] = "lamp", ["port"] = 8080, ["host"] = "10.0.0.5" });
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(0, "key order is not content");
        rig.StoredMetadata("a").Should().Equal(first);
    }

    [Fact]
    public async Task Addresses_discovered_in_a_different_order_are_not_a_change()
    {
        var addresses = Enumerable.Range(1, 80).Select(i => $"192.168.1.{i}").ToArray();
        var rig = BuildRig(Start);
        rig.Provider.Candidates.Add(MdnsCandidate("lamp", addresses));
        await rig.ScanAsync();
        var first = rig.StoredMetadata("a");
        rig.Backend.Writes = 0;

        rig.Provider.Candidates[0] = MdnsCandidate("lamp", addresses.Reverse());
        await rig.ScanAsync();

        rig.Backend.Writes.Should().Be(0, "the same address set is not a change, whatever order a replica heard it in");
        rig.StoredMetadata("a").Should().Equal(first);
    }

    [Fact]
    public async Task A_failed_insert_does_not_stop_a_later_candidate_from_being_persisted()
    {
        var rig = BuildRig(Start);
        rig.Saves.FailWhileTracking = "a";
        rig.Provider.Candidates.Add(Candidate("a"));
        rig.Provider.Candidates.Add(Candidate("b"));

        await rig.ScanAsync();

        rig.Log.Errors.Should().ContainSingle();
        (await rig.RowAsync("b")).Identifier.Should().Be("b");
        (await rig.CountRowsAsync("a")).Should().Be(0, "a candidate whose save failed must not be retried by the next one");
    }

    private static DiscoveredCandidate MdnsCandidate(string name, IEnumerable<string> addresses)
    {
        var info = new MdnsDiscoveryProvider.MdnsServiceInfo { InstanceName = $"{name}._hap._tcp.local", Host = "lamp.local", Port = 80 };
        foreach (var address in addresses) info.Addresses.TryAdd(address, true);
        return MdnsDiscoveryProvider.BuildCandidate(info) with { Type = "test", Identifier = "a" };
    }
}
