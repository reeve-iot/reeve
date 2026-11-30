using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Secrets;

[Collection("InfrastructureIntegration")]
public sealed class ScopedSecretRefreshHostTests
{
    [Fact]
    public async Task Malformed_manifest_refresh_scan_collects_every_workload_reference()
    {
        var name = nameof(Malformed_manifest_refresh_scan_collects_every_workload_reference);
        using var db = TestDbContextFactory.Create(name);
        var pluginInstanceId = Guid.NewGuid();
        const string pluginType = "plugin.malformed";
        db.PluginInstances.Add(new PluginInstance(pluginInstanceId, pluginType, "test", true, DateTimeOffset.UtcNow));
        var installation = new PluginInstallation(Guid.NewGuid(), pluginType, "1.0.0", Guid.Empty, DateTimeOffset.UtcNow);
        installation.SetArtifactSnapshot(null, "not-json");
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();

        var workload = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, pluginType, "main", DateTimeOffset.UtcNow, false);
        workload.SetResolvedParameters(new Dictionary<string, string?>
        {
            ["unlisted"] = "ref:vault:app/unlisted#key",
            ["password"] = "ref:vault:app/password#key",
        }, DateTimeOffset.UtcNow);
        var workloads = Substitute.For<IWorkloadInstanceRepository>();
        workloads.ListAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { workload });
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(provider.GetRequiredService<ReeveDbContext>(),
            TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance));
        services.AddSingleton(workloads);
        services.AddSingleton(new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()));
        await using var provider = services.BuildServiceProvider();
        var host = new ScopedSecretRefreshHost(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScopedSecretRefreshHost>.Instance,
            new ConfigurationBuilder().Build());

        var references = await host.GetReferencedSecretsAsync(CancellationToken.None);

        references.Should().BeEquivalentTo("vault:app/unlisted#key", "vault:app/password#key");
    }

    [Fact]
    public async Task A_rotation_restarts_only_enabled_instances_that_reference_the_changed_secret_and_no_instance_being_deleted()
    {
        var name = nameof(A_rotation_restarts_only_enabled_instances_that_reference_the_changed_secret_and_no_instance_being_deleted);
        using var db = TestDbContextFactory.Create(name);
        var store = IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        async Task<Guid> AddAsync(bool enabled, string reference)
        {
            var id = Guid.NewGuid();
            db.PluginInstances.Add(new PluginInstance(id, "plugin.test", id.ToString("N"), enabled, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await store.SaveRawInstanceConfigAsync(id, new Dictionary<string, string> { ["token"] = reference }, ["token"], DateTimeOffset.UtcNow);
            return id;
        }
        var usesRotated = await AddAsync(enabled: true, "ref:vault:app/rotated#k");
        var usesOther = await AddAsync(enabled: true, "ref:vault:app/other#k");
        var disabled = await AddAsync(enabled: false, "ref:vault:app/rotated#k");
        var deleting = await AddAsync(enabled: true, "ref:vault:app/rotated#k");
        await Reeve.Infrastructure.IntegrationTests.Plugins.PluginInstanceDeletingRows.MarkDeletingAsync(
            db, deleting, DateTimeOffset.UtcNow, "teardown faulted");
        var manager = Substitute.For<IPluginInstanceManager>();
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(provider.GetRequiredService<ReeveDbContext>(),
            TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance));
        services.AddSingleton(manager);
        await using var provider = services.BuildServiceProvider();
        var host = new ScopedSecretRefreshHost(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScopedSecretRefreshHost>.Instance,
            new ConfigurationBuilder().Build());

        await host.RestartInstancesUsingAsync(new HashSet<string>(StringComparer.Ordinal) { "vault:app/rotated#k" }, CancellationToken.None);

        await manager.Received(1).RestartInstanceAsync(usesRotated, Arg.Any<CancellationToken>());
        await manager.DidNotReceive().RestartInstanceAsync(usesOther, Arg.Any<CancellationToken>());
        await manager.DidNotReceive().RestartInstanceAsync(disabled, Arg.Any<CancellationToken>());
        await manager.DidNotReceive().RestartInstanceAsync(deleting, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_restart_does_not_stop_the_other_instances_of_a_rotation_from_restarting()
    {
        var name = nameof(A_failed_restart_does_not_stop_the_other_instances_of_a_rotation_from_restarting);
        using var db = TestDbContextFactory.Create(name);
        var store = IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids)
        {
            db.PluginInstances.Add(new PluginInstance(id, "plugin.test", id.ToString("N"), true, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await store.SaveRawInstanceConfigAsync(id, new Dictionary<string, string> { ["token"] = "ref:vault:app/rotated#k" }, ["token"], DateTimeOffset.UtcNow);
        }
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.RestartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("plugin start failed")));
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(provider.GetRequiredService<ReeveDbContext>(),
            TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance));
        services.AddSingleton(manager);
        await using var provider = services.BuildServiceProvider();
        var host = new ScopedSecretRefreshHost(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScopedSecretRefreshHost>.Instance,
            new ConfigurationBuilder().Build());

        await host.RestartInstancesUsingAsync(new HashSet<string>(StringComparer.Ordinal) { "vault:app/rotated#k" }, CancellationToken.None);

        foreach (var id in ids)
            await manager.Received(1).RestartInstanceAsync(id, Arg.Any<CancellationToken>());
    }
}
