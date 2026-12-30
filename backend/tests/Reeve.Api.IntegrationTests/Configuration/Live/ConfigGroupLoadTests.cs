using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BabyMonitor.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;

namespace Reeve.Api.IntegrationTests.Configuration.Live;

[Collection("IntegrationTests")]
public sealed class ConfigGroupLoadTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task Every_group_loads_from_the_database()
    {
        await factory.ResetDatabaseAsync();
        await using var services = Groups();

        foreach (var snapshot in services.GetServices<IConfigSnapshot>())
        {
            await snapshot.ReloadAsync(CancellationToken.None);
        }

        services.GetServices<IConfigSnapshot>().Should().HaveCount(13).And.OnlyContain(snapshot => snapshot.Status.IsLoaded);
    }

    [Fact]
    public async Task A_new_area_label_is_a_change_of_the_matter_group_and_loading_it_again_is_not()
    {
        await factory.ResetDatabaseAsync();
        var plugin = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var device = await factory.CreateLogicalDeviceAsync("Vacuum", "Vacuum", null, plugin, "ext-1");
        await using var services = Groups();
        var (matter, changes) = await LoadedAsync<MatterBridgeState>(services, ConfigGroup.Matter);

        await SaveAsync(db => db.DeviceAreaLabels.Add(new DeviceAreaLabel(device, "7", "Kitchen")));
        await matter.ReloadAsync(CancellationToken.None);
        await matter.ReloadAsync(CancellationToken.None);

        changes().Should().Be(1);
    }

    [Fact]
    public async Task A_note_on_an_egress_entry_is_not_a_change_and_a_new_entry_is()
    {
        await factory.ResetDatabaseAsync();
        await SaveAsync(db => db.EgressAllowlistEntries.Add(Entry("first.example")));
        await using var services = Groups();
        var (egress, changes) = await LoadedAsync<EgressAllowlistSnapshot>(services, ConfigGroup.Egress);

        await SaveAsync(db => db.Entry(db.EgressAllowlistEntries.Single()).Property(entry => entry.Note).CurrentValue = "why it is here");
        await egress.ReloadAsync(CancellationToken.None);
        changes().Should().Be(0);
        await SaveAsync(db => db.EgressAllowlistEntries.Add(Entry("second.example")));
        await egress.ReloadAsync(CancellationToken.None);

        changes().Should().Be(1);
        services.GetRequiredService<IConfigView<EgressAllowlistSnapshot>>().Current.AllowedHostPatterns
            .Should().Contain(pattern => pattern.MatchesHost("second.example"));
    }

    private static EgressAllowlistEntry Entry(string host) => new(
        Guid.NewGuid(), EgressAllowlistEntryKind.Host, host, true, null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static async Task<(IConfigSnapshot Snapshot, Func<int> Changes)> LoadedAsync<TState>(IServiceProvider services, ConfigGroup group)
        where TState : class
    {
        var snapshot = services.GetServices<IConfigSnapshot>().Single(candidate => candidate.Group == group);
        await snapshot.ReloadAsync(CancellationToken.None);
        var changes = 0;
        services.GetRequiredService<IConfigView<TState>>().Changed += () => changes++;
        return (snapshot, () => changes);
    }

    private async Task SaveAsync(Action<ReeveDbContext> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private ServiceProvider Groups()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => factory.Services.GetRequiredService<ConfigurationDatabase>());
        services.AddSingleton(_ => factory.Services.GetRequiredService<OidcSettingsResolver>());
        services.AddSingleton(_ => factory.Services.GetRequiredService<RuntimeSettingsEncryptor>());
        return services
            .AddAccessConfigGroup()
            .AddHelpersConfigGroup()
            .AddAutomationsConfigGroup()
            .AddMatterConfigGroup()
            .AddEgressConfigGroup()
            .AddUtilityMetersConfigGroup()
            .AddHomeConfigGroup()
            .AddIndexesConfigGroup()
            .AddSignInConfigGroup()
            .AddObjectStorageConfigGroup()
            .AddMediaPlaneConfigGroup()
            .AddWorkflowsConfigGroup()
            .AddBabyMonitorConfigGroup()
            .BuildServiceProvider();
    }
}
