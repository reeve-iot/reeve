using AwesomeAssertions;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public abstract class PooledManagerTestBase : PluginInstanceManagerExitTestCore
{
    private const string FixtureName = "PluginForPool/PluginForPool";
    private const string FixtureTypeId = "pool-fixture";
    private const string InstalledVersion = "1.0.0";

    private readonly string database = "pooled_manager_" + Guid.NewGuid().ToString("N");

    protected IWorkloadDeviceIngestionResolver? WorkloadIngestion { get; set; }

    protected IWorkloadSessionResyncRequester? SessionResync { get; set; }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        if (WorkloadIngestion is not null)
            services.AddSingleton(WorkloadIngestion);
        if (SessionResync is not null)
            services.AddScoped(_ => SessionResync);
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database).ConfigureWarnings(IgnoreTransactions));
        services.AddScoped(_ => _audit);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator, Reeve.Infrastructure.Tests.Plugins.ConfigMigratorWithoutDatabaseLocks>();
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    protected void InstallPoolFixture(IReadOnlyCollection<string>? requestedPermissions = null)
    {
        Install(InstalledVersion, FixtureName, FixtureTypeId);
        using var db = NewDb();
        var installation = new PluginInstallation(
            Guid.NewGuid(), FixtureTypeId, InstalledVersion, Guid.NewGuid(), DateTimeOffset.UtcNow);
        if (requestedPermissions is not null)
        {
            installation.SetArtifactSnapshot(null, JsonSerializer.Serialize(new
            {
                pluginTypeId = FixtureTypeId,
                version = InstalledVersion,
                displayName = "Fixture",
                minSdkVersion = "1.0.0",
                dllAssetName = "PluginForPool.dll",
                sha256 = new string('0', 64),
                permissions = requestedPermissions,
            }));
        }

        db.PluginInstallations.Add(installation);
        db.PluginInstances.Add(new PluginInstance(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    protected void SetConfig(params (string Key, string Value)[] config) => SetConfig(_instanceId, config);

    protected void SetConfig(Guid instanceId, params (string Key, string Value)[] config)
    {
        var key = instanceId.ToString("N");
        using var db = NewDb();
        db.IntegrationSettings.RemoveRange(db.IntegrationSettings.Where(setting => setting.IntegrationKey == key));
        db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), key, "settings",
            JsonSerializer.Serialize(config.ToDictionary(pair => pair.Key, pair => pair.Value)), DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    protected static void RequireOk(CallResult result)
    {
        if (result is CallResult.Failed failed)
        {
            throw new InvalidOperationException($"The call failed: {failed.Reason}");
        }

        if (result is not CallResult.Ok)
        {
            throw new InvalidOperationException($"The call did not succeed: {result}");
        }
    }

    private protected async Task InstanceStartsOnTheReturnedPoolAsync(PluginInstanceManager manager, ProbeFile probe, PoolReplica returned)
    {
        await probe.WaitForLineAsync($"started {returned.ProcessId}");
        var (how, completion) = manager.RequestStart(_instanceId);
        if (how == PluginInstanceManager.StartRequest.Enqueued)
        {
            throw new InvalidOperationException("The plugin instance was not started by the recovery after the pool returned; the probe showed its start, yet no start was in flight and the instance was not running.");
        }

        RequireOk((await completion.WaitAsync(PoolHostContainer.Guard)).Result);
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Healthy);
    }

    protected void HostServicesAre(IPluginHostServices host) =>
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(host);

    protected IServiceScopeFactory InstallRecordScopes() => new ServiceCollection()
        .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database).ConfigureWarnings(IgnoreTransactions))
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    protected ReeveDbContext NewDb() => new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(database).ConfigureWarnings(IgnoreTransactions).Options);

    private static void IgnoreTransactions(WarningsConfigurationBuilder warnings) =>
        warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning);
}
