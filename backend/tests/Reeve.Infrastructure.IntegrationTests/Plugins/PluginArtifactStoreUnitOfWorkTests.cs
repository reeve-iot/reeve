using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginArtifactStoreUnitOfWorkTests
{
    private const string Digest = "27cbcaa04a6ca9a0af553eff14a3f20089c819628732bf567b363b7a84c9c7de";

    private static readonly byte[] Artifact = [0x1f, 0x8b, 0x08, 0x00, 0x42, 0x13];

    private static ServiceProvider BuildHost(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString));
        services.AddDbContextFactory<ObjectStorageGateDbContext>(options => options.UseNpgsql(connectionString));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton(_ => BackendCapReader.CreateForTests());
        services.AddScoped<DatabaseObjectStorageBackend>();
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());
        services.AddSingleton<MigrationStatusCache>();
        services.AddScoped<IObjectStorageBackendResolver>(sp => new KeyedBackendResolver(
            sp, sp.GetRequiredService<MigrationStatusCache>(), new[] { "db" }));
        services.AddSingleton<FilesystemBackendConfigReader>();
        services.AddSingleton<S3BackendConfigReader>();
        services.AddScoped<IObjectStorageGate, ObjectStorageGate>();
        services.AddScoped<IObjectStorageProvider, ObjectStorageProvider>();
        services.AddPluginArtifactStore();
        return services.BuildServiceProvider();
    }

    private static PluginInstallation StagedInstallation(string pluginTypeId)
        => new(Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_storage_call_in_the_callers_own_scope_leaves_what_the_caller_staged_uncommitted()
    {
        const string DatabaseName = "artifact_store_shared_scope_control";
        using var seed = await TestDbContextFactory.CreateAsync(DatabaseName);
        await using var host = BuildHost(TestDbContextFactory.ConnectionStringForTestDatabase(DatabaseName));

        using var callerScope = host.CreateScope();
        var callerDb = callerScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        callerDb.PluginInstallations.Add(StagedInstallation("control-plugin"));

        var sharedScopeStorage = callerScope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("plugin-artifacts");
        await sharedScopeStorage.PutBytesAsync(PluginArtifactStore.KeyFor(Digest), Artifact);

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.PluginInstallations.AnyAsync(row => row.PluginTypeId == "control-plugin"))
            .Should().BeFalse("the storage call must not commit the caller's pending work");
        (await sharedScopeStorage.GetBytesAsync(PluginArtifactStore.KeyFor(Digest))).Should().Equal(Artifact);
    }

    [Fact]
    public async Task A_put_leaves_the_installation_record_the_caller_staged_uncommitted()
    {
        const string DatabaseName = "artifact_store_put_keeps_caller_work_pending";
        using var seed = await TestDbContextFactory.CreateAsync(DatabaseName);
        await using var host = BuildHost(TestDbContextFactory.ConnectionStringForTestDatabase(DatabaseName));

        using var callerScope = host.CreateScope();
        var callerDb = callerScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        callerDb.PluginInstallations.Add(StagedInstallation("staged-plugin"));

        var store = callerScope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();
        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.PluginInstallations.AnyAsync(row => row.PluginTypeId == "staged-plugin"))
            .Should().BeFalse("an installation record must not reach the database ahead of the read-back that confirms its artifact");
        callerDb.ChangeTracker.HasChanges().Should().BeTrue("the caller's unit of work is the caller's alone to commit");
        (await store.GetAsync(Digest, CancellationToken.None))
            .Should().Equal(Artifact, "the put still has to have stored the artifact it was given");
    }

    [Fact]
    public async Task A_delete_leaves_the_work_the_caller_staged_uncommitted()
    {
        const string DatabaseName = "artifact_store_delete_keeps_caller_work_pending";
        using var seed = await TestDbContextFactory.CreateAsync(DatabaseName);
        await using var host = BuildHost(TestDbContextFactory.ConnectionStringForTestDatabase(DatabaseName));

        using (var writerScope = host.CreateScope())
        {
            await writerScope.ServiceProvider.GetRequiredService<IPluginArtifactStore>()
                .PutAsync(Digest, Artifact, CancellationToken.None);
        }

        using var callerScope = host.CreateScope();
        var callerDb = callerScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        callerDb.PluginInstallations.Add(StagedInstallation("deleting-plugin"));

        var store = callerScope.ServiceProvider.GetRequiredService<IPluginArtifactStore>();
        (await store.DeleteAsync(Digest, CancellationToken.None)).Should().BeTrue();

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.PluginInstallations.AnyAsync(row => row.PluginTypeId == "deleting-plugin"))
            .Should().BeFalse("removing an artifact must not commit whatever the uninstall path had staged");
        callerDb.ChangeTracker.HasChanges().Should().BeTrue("the caller's unit of work is the caller's alone to commit");
    }
}
