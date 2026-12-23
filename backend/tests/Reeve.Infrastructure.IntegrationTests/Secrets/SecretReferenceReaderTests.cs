using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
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
public sealed class SecretReferenceReaderTests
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
        services.AddSingleton(new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new DiscoveryMatcherIndex([])));
        await using var provider = services.BuildServiceProvider();
        var reader = new SecretReferenceReader(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<SecretReferenceReader>.Instance,
            new ConfigurationBuilder().Build());

        var occurrences = await reader.GetSecretReferenceOccurrencesAsync(CancellationToken.None);

        SecretReferenceReader.CollectRefreshReferences(occurrences).Should().BeEquivalentTo("vault:app/unlisted#key", "vault:app/password#key");
    }

    [Fact]
    public async Task A_disabled_plugin_and_one_being_deleted_are_not_listed_as_enabled()
    {
        var name = nameof(A_disabled_plugin_and_one_being_deleted_are_not_listed_as_enabled);
        using var db = TestDbContextFactory.Create(name);
        var now = DateTimeOffset.UtcNow;
        var enabled = new PluginInstance(Guid.NewGuid(), "plugin.test", "Living room", true, now);
        var disabled = new PluginInstance(Guid.NewGuid(), "plugin.test", "Attic", false, now);
        var deleting = new PluginInstance(Guid.NewGuid(), "plugin.test", "Cellar", true, now);
        db.PluginInstances.AddRange(enabled, disabled, deleting);
        await db.SaveChangesAsync();
        await Reeve.Infrastructure.IntegrationTests.Plugins.PluginInstanceDeletingRows.MarkDeletingAsync(
            db, deleting.Id, now, "teardown faulted");
        var services = new ServiceCollection();
        services.AddScoped(_ => TestDbContextFactory.Create(name, ensureFresh: false));
        await using var provider = services.BuildServiceProvider();
        var reader = new SecretReferenceReader(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<SecretReferenceReader>.Instance,
            new ConfigurationBuilder().Build());

        var listed = await reader.GetEnabledPluginNamesAsync(CancellationToken.None);

        listed.Should().Contain(enabled.Id, "Living room").And.NotContainKeys(disabled.Id, deleting.Id);
    }
}
