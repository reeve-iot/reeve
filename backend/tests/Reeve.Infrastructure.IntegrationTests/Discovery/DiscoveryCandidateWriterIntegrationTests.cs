using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryCandidateWriterIntegrationTests
{
    private const int TtlMinutes = 120;
    private static readonly DateTimeOffset Start = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    private sealed class CountingBackend(IObjectStorageBackend inner) : IObjectStorageBackend
    {
        public int Writes { get; set; }

        public Func<Task>? BeforeRead { get; set; }

        public string Name => inner.Name;
        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;
        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => inner.GetMetadataAsync(ns, key, ct);
        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);

        public async Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
        {
            if (BeforeRead is { } hook) await hook();
            return await inner.OpenReadAsync(ns, key, ct);
        }

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            Writes++;
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required string DatabaseName { get; init; }
        public required Func<ReeveDbContext, DiscoveryCandidateWriter> CreateWriter { get; init; }
        public List<DiscoveredCandidate> Candidates { get; } = [];
        public required TestClock Clock { get; init; }
        public required CountingBackend Backend { get; init; }
        public required WarningTrackingLogger<DiscoveryCandidateWriter> Log { get; init; }
        public required ReeveDbContext StorageDb { get; init; }
        public required IAuditWriter Audit { get; init; }

        public int DetectedAudits => Audit.ReceivedCalls()
            .Count(c => ((AuditEntry)c.GetArguments()[0]!).Action == "discovery.candidate.detected");

        public async Task<int> WriteAsync()
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            return await CreateWriter(db).WriteAsync(Candidates, CancellationToken.None);
        }

        public async Task<CandidateEntity> RowAsync(string identifier)
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            return await db.DiscoveredCandidates.AsNoTracking().SingleAsync(c => c.Identifier == identifier);
        }

        public async Task DismissAsync(string identifier)
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            (await db.DiscoveredCandidates.SingleAsync(c => c.Identifier == identifier)).Dismiss(Clock.UtcNow);
            await db.SaveChangesAsync();
        }

        public async Task<byte[]?> StoredMetadataAsync(string identifier, string type = "test")
        {
            await using var stored = await Backend.OpenReadAsync(
                "core:discovery", CandidateEntity.MetadataKey(type, identifier), CancellationToken.None);
            if (stored is null) return null;
            using var bytes = new MemoryStream();
            await stored.CopyToAsync(bytes);
            return bytes.ToArray();
        }

        public async Task<int> RowCountAsync()
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            return await db.DiscoveredCandidates.AsNoTracking().CountAsync();
        }

        public async Task DeleteRowsAsync()
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            await db.DiscoveredCandidates.ExecuteDeleteAsync();
        }

        public ValueTask DisposeAsync() => StorageDb.DisposeAsync();
    }

    private static async Task<Rig> BuildRigAsync(string databaseName)
    {
        await (await TestDbContextFactory.CreateAsync(databaseName)).DisposeAsync();

        var storageDb = TestDbContextFactory.Create(databaseName, ensureFresh: false);
        var backend = new CountingBackend(new DatabaseObjectStorageBackend(
            storageDb, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests()));
        var clock = new TestClock(Start);

        var audit = Substitute.For<IAuditWriter>();
        var log = new WarningTrackingLogger<DiscoveryCandidateWriter>();
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()));
        var storage = TestObjectStorageProviderHelpers.CreateProvider(backend).ForCore("discovery");

        return new Rig
        {
            DatabaseName = databaseName,
            CreateWriter = db => new DiscoveryCandidateWriter(
                db,
                storage,
                registry,
                audit,
                Options.Create(new DiscoveryOptions { CandidateTtlMinutes = TtlMinutes }),
                TestDomainMetrics.Create(),
                clock,
                log),
            Clock = clock, Backend = backend, Log = log, StorageDb = storageDb, Audit = audit,
        };
    }

    private static DiscoveredCandidate Candidate(string identifier, string host = "10.0.0.5", string? suggested = null, string? txt = null) =>
        new("test", identifier, suggested, new Dictionary<string, object?> { ["host"] = host, ["port"] = 8080, ["txt"] = txt });

    [Fact]
    public async Task Unchanged_rescan_slides_the_expiry_and_keeps_the_first_seen_time_without_a_put()
    {
        await using var rig = await BuildRigAsync(nameof(Unchanged_rescan_slides_the_expiry_and_keeps_the_first_seen_time_without_a_put));
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();
        rig.Backend.Writes.Should().Be(1);
        rig.Backend.Writes = 0;

        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.WriteAsync();

        var row = await rig.RowAsync("a");
        row.FirstSeenUtc.Should().Be(Start);
        row.LastSeenUtc.Should().Be(Start.AddMinutes(5));
        row.ExpiresAtUtc.Should().Be(Start.AddMinutes(5 + TtlMinutes));
        rig.Backend.Writes.Should().Be(0);
        rig.Log.AssertNoWarningsOrErrors();
    }

    [Fact]
    public async Task Changed_suggested_plugin_type_alone_updates_the_column_without_a_put()
    {
        await using var rig = await BuildRigAsync(nameof(Changed_suggested_plugin_type_alone_updates_the_column_without_a_put));
        rig.Candidates.Add(Candidate("a", suggested: null));
        await rig.WriteAsync();
        rig.Backend.Writes = 0;

        rig.Candidates[0] = Candidate("a", suggested: "acme.plugin");
        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.WriteAsync();

        (await rig.RowAsync("a")).SuggestedPluginTypeId.Should().Be("acme.plugin");
        rig.Backend.Writes.Should().Be(0, "the suggested type is a column, not part of the stored metadata");
        rig.Log.AssertNoWarningsOrErrors();
    }

    [Fact]
    public async Task Row_deleted_between_the_read_and_the_refresh_is_not_an_error()
    {
        await using var rig = await BuildRigAsync(nameof(Row_deleted_between_the_read_and_the_refresh_is_not_an_error));
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();

        rig.Backend.BeforeRead = async () =>
        {
            rig.Backend.BeforeRead = null;
            await rig.DeleteRowsAsync();
        };
        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.WriteAsync();

        rig.Backend.BeforeRead.Should().BeNull("the hook fired, so the row really was removed after the scan had read it");
        (await rig.RowCountAsync()).Should().Be(0, "the refresh of a vanished row updates nothing and does not resurrect it");
        rig.Log.AssertNoWarningsOrErrors();
    }

    [Fact]
    public async Task A_batch_updates_the_known_devices_adds_the_new_ones_and_tells_equal_identifiers_of_two_types_apart()
    {
        await using var rig = await BuildRigAsync(nameof(A_batch_updates_the_known_devices_adds_the_new_ones_and_tells_equal_identifiers_of_two_types_apart));
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();

        rig.Clock.UtcNow = Start.AddMinutes(5);
        rig.Candidates.Add(Candidate("a") with { Type = "other" });
        rig.Candidates.Add(Candidate("b"));
        (await rig.WriteAsync()).Should().Be(3);

        (await rig.RowCountAsync()).Should().Be(3);
        (await rig.RowAsync("b")).FirstSeenUtc.Should().Be(Start.AddMinutes(5));
        rig.Log.AssertNoWarningsOrErrors();
    }

    [Fact]
    public async Task Unchanged_scan_ignores_metadata_keys_outside_the_allowlist()
    {
        await using var rig = await BuildRigAsync(nameof(Unchanged_scan_ignores_metadata_keys_outside_the_allowlist));
        rig.Candidates.Add(Candidate("a", txt: "first"));
        await rig.WriteAsync();
        rig.Backend.Writes = 0;

        rig.Candidates[0] = Candidate("a", txt: "second");
        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(0, "only allowlisted metadata is persisted, so a TXT change is not a change");
    }

    [Fact]
    public async Task Changed_metadata_writes_exactly_once_and_then_settles()
    {
        await using var rig = await BuildRigAsync(nameof(Changed_metadata_writes_exactly_once_and_then_settles));
        rig.Candidates.Add(Candidate("a", host: "10.0.0.5"));
        await rig.WriteAsync();
        rig.Backend.Writes = 0;

        rig.Candidates[0] = Candidate("a", host: "10.0.0.9");
        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(1);
        Encoding.UTF8.GetString((await rig.StoredMetadataAsync("a"))!).Should().Contain("10.0.0.9");

        await rig.WriteAsync();
        rig.Backend.Writes.Should().Be(1, "the changed metadata is the new baseline, so the next identical scan writes nothing");
    }

    [Fact]
    public async Task Candidate_whose_metadata_object_is_missing_is_rewritten()
    {
        await using var rig = await BuildRigAsync(nameof(Candidate_whose_metadata_object_is_missing_is_rewritten));
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();
        await rig.Backend.DeleteAsync("core:discovery", CandidateEntity.MetadataKey("test", "a"), CancellationToken.None);
        rig.Backend.Writes = 0;

        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(1, "an unchanged row with no stored metadata must be healed, not skipped");
        (await rig.StoredMetadataAsync("a")).Should().NotBeNull();
    }

    [Fact]
    public async Task Audit_fires_once_per_new_identity_and_not_on_each_scan()
    {
        await using var rig = await BuildRigAsync(nameof(Audit_fires_once_per_new_identity_and_not_on_each_scan));
        rig.Candidates.Add(Candidate("a"));

        await rig.WriteAsync();
        await rig.WriteAsync();
        await rig.WriteAsync();
        rig.DetectedAudits.Should().Be(1);

        rig.Candidates.Add(Candidate("b"));
        await rig.WriteAsync();
        rig.DetectedAudits.Should().Be(2, "a second identity gets its own event");
    }

    [Fact]
    public async Task A_dismissed_candidate_seen_again_stays_dismissed()
    {
        await using var rig = await BuildRigAsync(nameof(A_dismissed_candidate_seen_again_stays_dismissed));
        rig.Candidates.Add(Candidate("a"));
        await rig.WriteAsync();
        await rig.DismissAsync("a");

        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.WriteAsync();

        var row = await rig.RowAsync("a");
        row.DismissedAtUtc.Should().Be(Start);
        row.LastSeenUtc.Should().Be(Start.AddMinutes(5));
    }

    [Fact]
    public async Task Metadata_keys_in_a_different_order_are_not_a_change()
    {
        await using var rig = await BuildRigAsync(nameof(Metadata_keys_in_a_different_order_are_not_a_change));
        rig.Candidates.Add(new DiscoveredCandidate("test", "a", null,
            new Dictionary<string, object?> { ["host"] = "10.0.0.5", ["port"] = 8080, ["name"] = "lamp" }));
        await rig.WriteAsync();
        var first = await rig.StoredMetadataAsync("a");
        rig.Backend.Writes = 0;

        rig.Candidates[0] = new DiscoveredCandidate("test", "a", null,
            new Dictionary<string, object?> { ["name"] = "lamp", ["port"] = 8080, ["host"] = "10.0.0.5" });
        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(0, "key order is not content");
        (await rig.StoredMetadataAsync("a")).Should().Equal(first);
    }

    [Fact]
    public async Task Addresses_discovered_in_a_different_order_are_not_a_change()
    {
        var addresses = Enumerable.Range(1, 80).Select(i => $"192.168.1.{i}").ToArray();
        await using var rig = await BuildRigAsync(nameof(Addresses_discovered_in_a_different_order_are_not_a_change));
        rig.Candidates.Add(MdnsCandidate("lamp", addresses));
        await rig.WriteAsync();
        var first = await rig.StoredMetadataAsync("a");
        rig.Backend.Writes = 0;

        rig.Candidates[0] = MdnsCandidate("lamp", addresses.Reverse());
        await rig.WriteAsync();

        rig.Backend.Writes.Should().Be(0, "the same address set is not a change, whatever order a replica heard it in");
        (await rig.StoredMetadataAsync("a")).Should().Equal(first);
    }

    [Fact]
    public async Task A_device_that_a_scan_found_and_a_session_reports_is_one_row()
    {
        await using var rig = await BuildRigAsync(nameof(A_device_that_a_scan_found_and_a_session_reports_is_one_row));
        rig.Candidates.Add(Candidate("a") with { Type = "ble" });
        await rig.WriteAsync();
        await using var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(rig.DatabaseName, ensureFresh: false))
            .AddScoped(scoped => rig.CreateWriter(scoped.GetRequiredService<ReeveDbContext>()))
            .BuildServiceProvider();
        using var session = new SessionDiscoveryCandidateProvider(
            services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<SessionDiscoveryCandidateProvider>.Instance);

        session.TryEnqueue(new DiscoveryCandidateEnvelope(
            "ble", "a", new Dictionary<string, object?> { ["name"] = "from the session" }, Start)).Should().BeTrue();
        await session.StopAsync(CancellationToken.None);

        (await rig.RowCountAsync()).Should().Be(1);
        Encoding.UTF8.GetString((await rig.StoredMetadataAsync("a", "ble"))!).Should().Contain("from the session");
        rig.DetectedAudits.Should().Be(1);
    }

    private static DiscoveredCandidate MdnsCandidate(string name, IEnumerable<string> addresses)
    {
        var info = new MdnsDiscoveryProvider.MdnsServiceInfo { InstanceName = $"{name}._hap._tcp.local", Host = "lamp.local", Port = 80 };
        foreach (var address in addresses) info.Addresses.TryAdd(address, true);
        return MdnsDiscoveryProvider.BuildCandidate(info) with { Type = "test", Identifier = "a" };
    }
}
