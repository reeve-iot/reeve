using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Reflection.Emit;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Application.Versioning;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class StartBuildsFromTheGenerationTests : PluginInstanceManagerExitTestBase
{
    private readonly string _database = "start_from_generation_" + Guid.NewGuid().ToString("N");
    private readonly FakeGenerationStore _generations = new();
    private readonly PluginGenerationGuard _guard;
    private readonly IAuditWriter _auditWriter = Substitute.For<IAuditWriter>();
    private IServiceScopeFactory? _scopes;

    public StartBuildsFromTheGenerationTests()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns((IClusterScope?)null);
        _guard = new PluginGenerationGuard(_generations, scopes);
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) =>
        new GenerationPluginInstanceRowStore(_guard);

    protected override IPluginGenerationGuard CreateGenerationGuard() => _guard;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton(_auditWriter);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        return _scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private FakeGeneration Publish(Guid id, bool enabled, long revision, params string[] grantedCodes) =>
        _generations.Publish(
            (PluginInstanceConvergence.AggregateType, PluginInstanceState.Build([(id, TypeId, enabled, revision)], null)),
            (PluginGrantConvergence.AggregateType, PluginGrantState.Build(
                [new PluginGrant(PluginGrant.BundledRepositoryId, TypeId, grantedCodes, [], [], DateTimeOffset.UtcNow)], null)));

    private PluginHostServicesContext[] HostServicesContexts() =>
        _hostServices.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IPluginHostServicesFactory.CreateAsync))
            .Select(call => (PluginHostServicesContext)call.GetArguments()[0]!)
            .ToArray();

    private IGeneration?[] BuiltOnGenerations() =>
        _hostServices.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IPluginHostServicesFactory.CreateAsync))
            .Select(call => ((PluginHostServicesContext)call.GetArguments()[0]!).BuiltOn)
            .ToArray();

    [Fact]
    public async Task A_start_refuses_a_newer_runtime_entry_and_records_the_host_upgrade_remedy()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        ManagerRuntimeVersion = new HostRuntimeVersion(runtimeMajor);
        var install = Path.Combine(_root, "future", "1.0.0");
        Directory.CreateDirectory(install);
        var entry = Path.Combine(install, "Reeve.Plugins.Future.dll");
        var builder = new PersistedAssemblyBuilder(new AssemblyName("FuturePlugin"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{runtimeMajor + 1}.0"]));
        builder.DefineDynamicModule("main");
        using (var stream = File.Create(entry)) builder.Save(stream);
        File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName),
            "{\"pluginTypeId\":\"lazy-dependency\",\"version\":\"1.0.0\",\"minSdkVersion\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Future.dll\"}");

        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1);
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Failed>()
            .Which.Reason.Should().Contain($"requires .NET {runtimeMajor + 1}");
        await _auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.load.rejected"), Arg.Any<CancellationToken>());
        manager.GetHostUpgradeRequired(id).Should().Contain($"requires .NET {runtimeMajor + 1}");
        manager.IsInstanceRunning(id).Should().BeFalse();
        manager.GetHealthSnapshot(id).FaultedReason.Should().Contain($"requires .NET {runtimeMajor + 1}");
        BuiltOnGenerations().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_refused_for_a_builds_manifest_is_invalid_and_asks_for_no_host_upgrade()
    {
        var install = Path.Combine(_root, "listed", "1.0.0");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName),
            "{\"pluginTypeId\":\"lazy-dependency\",\"version\":\"1.0.0\",\"dllAssetName\":\"A.dll\",\"builds\":[{\"runtime\":\"net10.0\",\"dllAssetName\":\"A.dll\"}]}");
        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1);
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("invalid_manifest");
        manager.GetHostUpgradeRequired(id).Should().BeNull("no host upgrade cures an unreadable manifest");
        manager.GetHealthSnapshot(id).FaultedReason.Should().Be("invalid_manifest");
    }

    [Fact]
    public async Task A_start_on_the_generation_that_carries_the_write_builds_from_it_and_registers()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        var written = Publish(id, enabled: true, revision: 1, PluginPermissions.DevicesRead);

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString(), "the row and the grant it read are the ones Current still holds");
        manager.IsInstanceRunning(id).Should().BeTrue();
        BuiltOnGenerations().Should().ContainSingle().Which.Should().BeSameAs(written,
            "the grant is read from the generation the build began on, not from the table");
    }

    [Fact]
    public async Task A_start_says_in_its_host_services_that_its_id_is_a_plugin_instance()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1, PluginPermissions.DevicesRead);

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        var context = HostServicesContexts().Should().ContainSingle().Subject;
        context.Flow.Should().Be(PluginHostServicesFlow.SteadyState);
        context.PluginInstanceId.Should().Be(id);
    }

    [Fact]
    public async Task A_start_hands_the_stored_instance_config_to_its_host_services()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1, PluginPermissions.DevicesRead);
        var stored = new Dictionary<string, string> { ["OnvifHost"] = "192.168.1.20:8899", ["Label"] = "Porch" };
        using (var scope = _scopes!.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>()
                .SaveInstanceConfigAsync(id, stored, null, DateTimeOffset.UnixEpoch, CancellationToken.None);

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        HostServicesContexts().Should().ContainSingle().Which.Config.Should().BeEquivalentTo(stored,
            "the host resolves an instance's config host tokens from the config its host services receive");
    }

    [Fact]
    public async Task A_start_whose_row_is_absent_from_the_generation_builds_nothing()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(Guid.NewGuid(), enabled: true, revision: 1);

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.NotStarted>();
        manager.IsInstanceRunning(id).Should().BeFalse();
        BuiltOnGenerations().Should().BeEmpty();
    }

    [Fact]
    public async Task The_boot_roster_and_the_recovery_sweep_leave_a_disabled_row_stopped()
    {
        var manager = NewManager(new StubFactory());
        _records.MarkBootFinished();
        Publish(Guid.NewGuid(), enabled: false, revision: 1);

        (await new GenerationPluginInstanceRowStore(_guard).LoadEnabledAsync(default)).Should().BeEmpty();
        (await manager.RecoverEnabledInstancesAsync(default)).Should().Be(0);
        BuiltOnGenerations().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_whose_row_is_disabled_in_the_generation_builds_nothing()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(id, enabled: false, revision: 1);

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.NotStarted>();
        BuiltOnGenerations().Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_edit_that_lands_while_the_instance_is_being_built_is_not_published_over()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Publish(id, enabled: true, revision: 2);
                return Task.FromResult(Substitute.For<IPluginHostServices>());
            });

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Cancelled>("the copy was built from a row the newer generation replaced");
        manager.IsInstanceRunning(id).Should().BeFalse();
    }

    [Fact]
    public async Task A_change_to_another_instance_while_the_instance_is_being_built_still_registers_it()
    {
        var manager = NewManager(new StubFactory());
        var id = Guid.NewGuid();
        Publish(id, enabled: true, revision: 1, PluginPermissions.DevicesRead);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _generations.Publish((PluginInstanceConvergence.AggregateType,
                    PluginInstanceState.Build([(id, TypeId, true, 1L), (Guid.NewGuid(), TypeId, true, 9L)], null)));
                return Task.FromResult(Substitute.For<IPluginHostServices>());
            });

        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString(), "the state of this instance's own key is the object it was built from");
        manager.IsInstanceRunning(id).Should().BeTrue();
    }
}
