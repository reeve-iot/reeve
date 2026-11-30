using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class ObjectStorageCapInvalidationTests : IDisposable
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("payload");

    private readonly string _fsRoot;

    public ObjectStorageCapInvalidationTests()
    {
        _fsRoot = Path.Combine(Path.GetTempPath(), "fs-cap-invalidation", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fsRoot);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_fsRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static async Task SetCapAsync(ObjectStorageReplica replica, string backend, long cap)
    {
        using var scope = replica.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRuntimeSettingsStore>().SetAsync(
            BackendCapReader.RuntimeSettingsCategory, BackendCapReader.BackendCapsKey,
            new Dictionary<string, long> { [backend] = cap }, sensitive: false);
    }

    [Fact]
    public async Task The_engine_reads_fresh_caps_when_it_starts_a_run()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(The_engine_reads_fresh_caps_when_it_starts_a_run));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot, databaseBackedCaps: true);
        await replica.PutAsync("object", Payload);
        await SetCapAsync(replica, "fs", 1_000_000);
        var caps = replica.Services.GetRequiredService<BackendCapReader>();
        caps.Invalidate();
        caps.GetCap("fs").Should().Be(1_000_000);
        await SetCapAsync(replica, "fs", 1);
        caps.GetCap("fs").Should().Be(1_000_000, "the reader still serves the cached snapshot until something invalidates it");
        var id = await replica.InsertMigrationAsync(ObjectStorageMigrationStatus.Pending);

        await replica.Engine.RunAsync(id, new TestOwnedContext(), CancellationToken.None);

        (await replica.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Failed,
            "the run drops the cached caps first, so the lowered target cap rejects the object");
    }

    [Fact]
    public async Task A_follower_drops_cached_caps_when_the_migration_history_changes_under_an_unchanged_active_provider()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_follower_drops_cached_caps_when_the_migration_history_changes_under_an_unchanged_active_provider));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot, databaseBackedCaps: true);
        var caps = replica.Services.GetRequiredService<BackendCapReader>();
        var hosted = new ObjectStorageMigrationHostedService(
            replica.Services.GetRequiredService<IServiceScopeFactory>(),
            replica.Cache,
            new ObjectStorageMigrationJob(
                replica.Services.GetRequiredService<IServiceScopeFactory>(), replica.Cache, replica.Engine,
                TimeProvider.System, NullLogger<ObjectStorageMigrationJob>.Instance),
            NullLogger<ObjectStorageMigrationHostedService>.Instance,
            Substitute.For<IClusterBus>());
        await replica.InsertMigrationAsync(ObjectStorageMigrationStatus.Done, activeBackendAfter: "fs");
        await SetCapAsync(replica, "fs", 111);
        caps.GetCap("fs").Should().Be(111);
        await hosted.RunPollTickAsync(CancellationToken.None);

        await SetCapAsync(replica, "fs", 222);
        await replica.InsertMigrationAsync(ObjectStorageMigrationStatus.Done);
        await hosted.RunPollTickAsync(CancellationToken.None);

        caps.GetCap("fs").Should().Be(222);
    }
}
