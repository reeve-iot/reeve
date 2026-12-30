using System.Text;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

internal sealed class DiscoveryCandidateWorld : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext database;
    private readonly ServiceProvider services;

    private DiscoveryCandidateWorld(ReeveDbContext database, DiscoveryOptions options)
    {
        this.database = database;
        var composed = new ServiceCollection();
        Compose(composed, database.Database.GetConnectionString()!, options);
        composed.AddSingleton<IApplicationScopes, ApplicationScopes>();
        services = composed.BuildServiceProvider();
    }

    public CommandCounter Commands { get; } = new();

    public FakeTimeProvider Time { get; } = new(Start);

    public IAuditWriter Audit { get; } = Substitute.For<IAuditWriter>();

    public string? DetailsThatCannotBeDeleted { get; set; }

    public DiscoveryCandidateList List { get; private set; } = null!;

    public int DetectedAudits => Audit.ReceivedCalls()
        .Count(call => ((AuditEntry)call.GetArguments()[0]!).Action == "discovery.candidate.detected");

    public static async Task<DiscoveryCandidateWorld> CreateAsync(DiscoveryOptions? options = null)
    {
        var world = new DiscoveryCandidateWorld(await TestDbContextFactory.CreateAsync(), options ?? new DiscoveryOptions());
        await world.RestartAsync();
        return world;
    }

    public async Task RestartAsync() =>
        List = await DiscoveryCandidateList.ReadAsync(
            services.GetRequiredService<IApplicationScopes>(), Time, NullLogger.Instance, CancellationToken.None);

    public Task<SightingsOutcome> SeeAsync(params DeviceSighting[] sightings) => List.SeenAsync(sightings);

    public async Task<int> StatementsOfAsync(Func<Task> work)
    {
        var before = Commands.Total;
        await work();
        return Commands.Total - before;
    }

    public async Task<List<DiscoveredCandidate>> RowsAsync()
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DiscoveredCandidates.AsNoTracking().ToListAsync();
    }

    public async Task AddRowAsync(string identifier, DateTimeOffset lastSeen)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(new DiscoveredCandidate(
            Guid.NewGuid(), "ble", identifier, null, lastSeen, lastSeen, lastSeen + TimeSpan.FromHours(1)));
        await db.SaveChangesAsync();
    }

    public async Task<string?> StoredDetailsAsync(string identifier)
    {
        await using var scope = services.CreateAsyncScope();
        var bytes = await Storage(scope).GetBytesAsync(DiscoveredCandidate.MetadataKey("ble", identifier));
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task StoreDetailsAsync(string identifier, string details)
    {
        await using var scope = services.CreateAsyncScope();
        await Storage(scope).PutBytesAsync(DiscoveredCandidate.MetadataKey("ble", identifier), Encoding.UTF8.GetBytes(details));
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        await database.DisposeAsync();
    }

    private static IObjectStorage Storage(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredKeyedService<IObjectStorage>("core:discovery");

    private void Compose(IServiceCollection composed, string connectionString, DiscoveryOptions options) =>
        Compose(composed, connectionString, options, Audit, Commands, key => key == DetailsThatCannotBeDeleted);

    public static void Compose(
        IServiceCollection composed, string connectionString, DiscoveryOptions options, IAuditWriter audit, CommandCounter commands,
        Func<string, bool> cannotBeDeleted)
    {
        composed.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString).UseTimescaleDb().AddInterceptors(commands).Options));
        composed.AddKeyedScoped<IObjectStorage>("core:discovery", (provider, _) => TestObjectStorageProviderHelpers.CreateProvider(
            new RefusingDeletes(
                new DatabaseObjectStorageBackend(
                    provider.GetRequiredService<ReeveDbContext>(),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider),
                    BackendCapReader.CreateForTests()),
                cannotBeDeleted)).ForCore("discovery"));
        composed.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        composed.AddSingleton(audit);
        composed.AddSingleton(TestDomainMetrics.Create());
    }

    private sealed class RefusingDeletes(IObjectStorageBackend inner, Func<string, bool> refuses) : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) => inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct) =>
            inner.WriteAsync(ns, key, data, size, sensitive, ct);

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            refuses(key) ? throw new IOException("the store is read-only") : inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);
    }
}
