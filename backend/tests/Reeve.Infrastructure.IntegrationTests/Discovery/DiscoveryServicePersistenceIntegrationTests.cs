using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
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
public sealed class DiscoveryServicePersistenceIntegrationTests
{
    private const int TtlMinutes = 120;
    private static readonly DateTimeOffset Start = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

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
        public required DiscoveryService Service { get; init; }
        public required ScriptedProvider Provider { get; init; }
        public required TestClock Clock { get; init; }
        public required CountingBackend Backend { get; init; }
        public required WarningTrackingLogger<DiscoveryService> Log { get; init; }
        public required ReeveDbContext StorageDb { get; init; }

        public Task ScanAsync() => Service.RunScanAsync(actorUserId: null, CancellationToken.None);

        public async Task<CandidateEntity> RowAsync(string identifier)
        {
            await using var db = TestDbContextFactory.Create(DatabaseName, ensureFresh: false);
            return await db.DiscoveredCandidates.AsNoTracking().SingleAsync(c => c.Identifier == identifier);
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

        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(Substitute.For<IAuditWriter>());
        services.AddSingleton<IObjectStorageProvider>(TestObjectStorageProviderHelpers.CreateProvider(backend));
        var sp = services.BuildServiceProvider();

        var provider = new ScriptedProvider();
        var log = new WarningTrackingLogger<DiscoveryService>();
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetDiscoveryProviders().Returns(Array.Empty<IDiscoveryProvider>());

        var service = new DiscoveryService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            [provider],
            registry,
            instanceManager,
            Options.Create(new DiscoveryOptions { CandidateTtlMinutes = TtlMinutes }),
            TestDomainMetrics.Create(),
            Substitute.For<ISafeModeState>(),
            clock,
            log);

        return new Rig
        {
            DatabaseName = databaseName, Service = service, Provider = provider, Clock = clock,
            Backend = backend, Log = log, StorageDb = storageDb,
        };
    }

    private static DiscoveredCandidate Candidate(string identifier, string? suggested = null) =>
        new("test", identifier, suggested, new Dictionary<string, object?> { ["host"] = "10.0.0.5", ["port"] = 8080 });

    [Fact]
    public async Task Unchanged_rescan_slides_the_expiry_and_keeps_the_first_seen_time_without_a_put()
    {
        await using var rig = await BuildRigAsync(nameof(Unchanged_rescan_slides_the_expiry_and_keeps_the_first_seen_time_without_a_put));
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();
        rig.Backend.Writes.Should().Be(1);
        rig.Backend.Writes = 0;

        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.ScanAsync();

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
        rig.Provider.Candidates.Add(Candidate("a", suggested: null));
        await rig.ScanAsync();
        rig.Backend.Writes = 0;

        rig.Provider.Candidates[0] = Candidate("a", suggested: "acme.plugin");
        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.ScanAsync();

        (await rig.RowAsync("a")).SuggestedPluginTypeId.Should().Be("acme.plugin");
        rig.Backend.Writes.Should().Be(0, "the suggested type is a column, not part of the stored metadata");
        rig.Log.AssertNoWarningsOrErrors();
    }

    [Fact]
    public async Task Row_deleted_between_the_read_and_the_refresh_is_not_an_error()
    {
        await using var rig = await BuildRigAsync(nameof(Row_deleted_between_the_read_and_the_refresh_is_not_an_error));
        rig.Provider.Candidates.Add(Candidate("a"));
        await rig.ScanAsync();

        rig.Backend.BeforeRead = async () =>
        {
            rig.Backend.BeforeRead = null;
            await rig.DeleteRowsAsync();
        };
        rig.Clock.UtcNow = Start.AddMinutes(5);
        await rig.ScanAsync();

        rig.Backend.BeforeRead.Should().BeNull("the hook fired, so the row really was removed after the scan had read it");
        (await rig.RowCountAsync()).Should().Be(0, "the refresh of a vanished row updates nothing and does not resurrect it");
        rig.Log.AssertNoWarningsOrErrors();
    }
}
