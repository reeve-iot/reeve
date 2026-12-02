using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginHostSerializedTypeCollectibilityTests : PluginInstanceManagerExitTestCore
{
    private const string Fixture = "PluginWithHostSerializedTypes/PluginWithHostSerializedTypes";
    private const string AuditVendor = "fixture-vendor";
    private const string FaultReason = "fixture-reason";
    private const string FailsStartWhenGranted = "fixture.fail-start";

    private readonly string _databaseName = "pim_host_serialized_" + Guid.NewGuid().ToString("N");
    private readonly string _auditDatabaseName = "pim_host_serialized_audit_" + Guid.NewGuid().ToString("N");
    private readonly List<string> _raisedIssueMetadata = [];
    private WeakReference? _loaded;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        services.AddScoped(_ => _audit);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    [Fact]
    public async Task A_stop_leaves_the_context_collectible_after_the_host_serialized_the_plugins_own_types()
    {
        var (manager, stopped) = await StartedPluginAsync();
        WrittenAuditMetadata().Should().HaveCount(2).And.OnlyContain(json => json.Contains(AuditVendor),
            "the host must have serialized the plugin's audit metadata for the stop to prove anything");
        _raisedIssueMetadata.Should().ContainSingle().Which.Should().Contain(FaultReason,
            "the host must have serialized the plugin's issue metadata for the stop to prove anything");

        await manager.StopInstanceAsync(_instanceId, default);

        CollectUntilDead(stopped).Should().BeTrue("metadata the host serialized must not keep the plugin's types cached");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_reload_leaves_the_replaced_context_collectible_after_the_host_serialized_the_plugins_own_types()
    {
        var (manager, replaced) = await StartedPluginAsync();

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        WrittenAuditMetadata().Should().HaveCount(4, "both the replaced and the replacing instance wrote their metadata");
        CollectUntilDead(replaced).Should().BeTrue("metadata the host serialized must not keep the replaced plugin's types cached");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_failed_start_leaves_the_context_collectible_after_the_host_serialized_the_plugins_own_types()
    {
        var manager = await StartPluginAsync(FailsStartWhenGranted);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the fixture throws once the host has serialized its metadata");
        WrittenAuditMetadata().Should().HaveCount(2).And.OnlyContain(json => json.Contains(AuditVendor));
        _raisedIssueMetadata.Should().ContainSingle().Which.Should().Contain(FaultReason);
        CollectUntilDead(_loaded!).Should().BeTrue("a start that failed is not coming back in this context");
        GC.KeepAlive(manager);
    }

    private async Task<(PluginInstanceManager Manager, WeakReference Assembly)> StartedPluginAsync()
    {
        var manager = await StartPluginAsync();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        return (manager, _loaded!);
    }

    private async Task<PluginInstanceManager> StartPluginAsync(params string[] granted)
    {
        Assert.SkipUnless(File.Exists(FixtureDll(Fixture)), "fixture DLLs not built in this configuration");
        Install("1.0.0", Fixture);
        using (var db = new ReeveDbContext(
                   new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options))
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        var hostServices = HostServicesOverTheRealSerializers();
        hostServices.GrantedPermissions.Returns(granted);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(hostServices)
            .AndDoes(_ => _loaded = ContextOf(_instanceId));
        var manager = NewManager();
        try
        {
            await manager.StartInstanceAsync(_instanceId, default);
        }
        catch (InvalidOperationException) when (granted.Contains(FailsStartWhenGranted))
        {
        }

        return manager;
    }

    private IPluginHostServices HostServicesOverTheRealSerializers()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var alerts = Substitute.For<IAlertRegistry>();
        alerts.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(call => _raisedIssueMetadata.Add(call.Arg<AlertRaiseRequest>().Payload.MetadataJson ?? ""));

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_auditDatabaseName));
        services.AddSingleton(clock);
        services.AddScoped<IAuditWriter>(provider => new AuditWriter(
            provider.GetRequiredService<ReeveDbContext>(), clock, NullLogger<AuditWriter>.Instance));
        services.AddSingleton(Substitute.For<IAlertLookup>());
        services.AddSingleton(alerts);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostServices = Substitute.For<IPluginHostServices>();
        hostServices.AuditSink.Returns(new PluginAuditSink(scopeFactory, TypeId, _instanceId));
        hostServices.IssueRegistry.Returns(new PluginIssueRegistry(
            _instanceId, scopeFactory, clock, NullLogger<PluginIssueRegistry>.Instance));
        return hostServices;
    }

    private List<string> WrittenAuditMetadata()
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_auditDatabaseName).Options);
        return db.AuditEntries.AsNoTracking().Select(entry => entry.MetadataJson ?? "").ToList();
    }

    private static bool CollectUntilDead(WeakReference context)
    {
        for (var i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ContextOf(Guid instanceId) =>
        new(AssemblyLoadContext.All.Single(c => c.Name == $"Plugin.{TypeId}.{instanceId:N}")
            .Assemblies.Single(a => a.GetName().Name == "PluginWithHostSerializedTypes"));
}
