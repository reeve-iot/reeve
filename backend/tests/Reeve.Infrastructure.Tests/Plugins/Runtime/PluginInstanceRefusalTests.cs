using System.Reflection;
using System.Reflection.Emit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceRefusalTests : IDisposable
{
    private const string TypeId = "acme.driver";
    private const string InstalledEntry = "/plugins/acme.dll";

    private static readonly SemVer NewerSdk = new(LoadedSdkVersion.Current.Major, LoadedSdkVersion.Current.Minor + 5, 0);

    private readonly string root = Path.Combine(Path.GetTempPath(), "plugin-refusals-" + Guid.NewGuid().ToString("N"));
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly IPooledInstances pooled = Substitute.For<IPooledInstances>();
    private readonly IPluginInstanceRowStore rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly IPluginAssemblyPaths paths = Substitute.For<IPluginAssemblyPaths>();
    private readonly IPooledPluginTypes types = Substitute.For<IPooledPluginTypes>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly CancellationTokenSource stopping = new();
    private readonly ServiceProvider services;

    public PluginInstanceRefusalTests()
    {
        Directory.CreateDirectory(root);
        services = new ServiceCollection().AddSingleton(audit).BuildServiceProvider();
        paths.Resolve(Arg.Any<string>()).Returns(new PluginAssemblyPathSelection.Missing(false));
        Row(TypeId);
    }

    public void Dispose()
    {
        services.Dispose();
        stopping.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private void Row(string typeId, bool enabled = true) => StoredRow(new PluginInstanceRow(typeId, enabled, 1));

    private void StoredRow(PluginInstanceRow? row) =>
        rows.LoadForStartAsync(instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>()).Returns(row);

    private PluginInstanceManager Manager(
        PluginRegistry? registry = null, IPluginAssemblyPaths? installed = null, IHostApplicationLifetime? lifetime = null) =>
        TestPluginInstanceManagers.Build(
            records, pooled, scopes: services.GetRequiredService<IServiceScopeFactory>(), registry: registry, rows: rows,
            paths: installed ?? paths, types: types, lifetime: lifetime);

    private InstalledAssemblyPaths InstalledUnderRoot(IHostRuntimeVersion host) => new(
        Options.Create(new PluginsOptions { PluginsDirectory = root }), Substitute.For<IServiceScopeFactory>(), host,
        NullLogger<InstalledAssemblyPaths>.Instance);

    private IReadOnlyList<FaultOccurrences> Occurrences(string typeId = TypeId) => records.Occurrences.ForType(typeId);

    private static PluginAssemblyPathSelection.Refused RefusedFor(SemVer? floor)
    {
        var verdict = SdkCompatibility.Judge(LoadedSdkVersion.Current, floor);
        verdict.IsCompatible.Should().BeFalse();
        return new PluginAssemblyPathSelection.Refused(
            new PluginEntry.Refused(PluginEntryRefusal.SdkIncompatible, RequiredSdkVersion: floor, Verdict: verdict), "1.0.0");
    }

    [Fact]
    public async Task A_start_whose_row_is_gone_is_not_started_and_records_nothing()
    {
        StoredRow(null);
        records.SetFinal(instanceId, TypeId, "3.0.0", InstanceStatus.Running);
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowGone));
        records.Get(instanceId).Should().BeNull("nothing may outlive an instance whose row is gone");
        Occurrences().Should().BeEmpty("a row that is gone is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_start_whose_row_is_disabled_is_not_started_and_records_nothing()
    {
        Row(TypeId, enabled: false);
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowDisabled));
        records.Get(instanceId).Should().BeNull("a start that did not run records nothing");
        Occurrences().Should().BeEmpty("a row that says disabled is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_reserved_type_id_faults_with_an_occurrence_at_no_version()
    {
        Row("types");
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Failed("reserved_plugin_type_id", null));
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, "types", null, InstanceStatus.Faulted));
        Occurrences("types").Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_pinned_assembly_whose_type_is_refused_faults_at_its_pin()
    {
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledEntry, "2.7.4", false));
        types.FactoryAt(TypeId, InstalledEntry).Returns(new PooledTypeSelection.Refused(
            "no_factory_declared", "The plugin declares no plugin type that runs instances.", RepeatsOnBoot: true));
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(CallResult.Failed.Refusal("The plugin declares no plugin type that runs instances.", "2.7.4", repeatsOnBoot: true));
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, TypeId, "2.7.4", InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be("2.7.4");
        manager.IsInstanceRunning(instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task An_installed_type_that_is_placed_in_no_pool_fails_and_its_health_says_so()
    {
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledEntry, "2.7.4", false));
        types.FactoryAt(TypeId, InstalledEntry).Returns(new PooledTypeSelection.Selected(Substitute.For<IPluginFactory>(), "2.7.4"));
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        var unplaced = PooledCallFailures.TypeUnplacedText(TypeId);
        result.Should().Be(new CallResult.Failed(unplaced, "2.7.4"));
        var health = manager.GetHealth(instanceId);
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be(unplaced);
    }

    [Fact]
    public async Task An_instanceless_type_is_not_applicable_and_leaves_no_record()
    {
        var changes = new List<string>();
        records.Changed += changes.Add;

        var result = await Manager(TestPluginInstanceManagers.EmptyRegistry(TypeId)).StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotApplicable());
        records.Get(instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
        changes.Should().BeEmpty("no start is ever shown");
    }

    [Fact]
    public async Task An_instanceless_type_with_its_dll_on_disk_is_skipped_before_it_is_judged()
    {
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledEntry, "2.7.4", false));

        var result = await Manager(TestPluginInstanceManagers.EmptyRegistry(TypeId)).StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotApplicable());
        types.DidNotReceiveWithAnyArgs().FactoryAt(default!, default!);
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_that_is_not_loaded_fails_at_no_version()
    {
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().BeNull();
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, TypeId, null, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not loaded*");
    }

    [Fact]
    public async Task A_refusal_that_stands_already_is_recorded_once()
    {
        var manager = Manager();

        await manager.StartInstanceWithResultAsync(instanceId, default);
        await manager.StartInstanceWithResultAsync(instanceId, default);

        Occurrences().Should().ContainSingle().Which.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_newer_runtime_entry_is_refused_audited_once_and_records_the_host_upgrade_remedy()
    {
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var install = Path.Combine(root, "future", "1.0.0");
        Directory.CreateDirectory(install);
        var builder = new PersistedAssemblyBuilder(new AssemblyName("FuturePlugin"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{runtimeMajor + 1}.0"]));
        builder.DefineDynamicModule("main");
        using (var stream = File.Create(Path.Combine(install, "Reeve.Plugins.Future.dll")))
            builder.Save(stream);
        File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{TypeId}}","version":"1.0.0","minSdkVersion":"1.0.0","dllAssetName":"Reeve.Plugins.Future.dll"}""");
        var manager = Manager(installed: InstalledUnderRoot(new HostRuntimeVersion(runtimeMajor)));

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);
        await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain($"requires .NET {runtimeMajor + 1}");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected"), Arg.Any<CancellationToken>());
        manager.GetHostUpgradeRequired(instanceId).Should().Contain($"requires .NET {runtimeMajor + 1}");
        manager.IsInstanceRunning(instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(instanceId).FaultedReason.Should().Contain($"requires .NET {runtimeMajor + 1}");
    }

    [Fact]
    public async Task A_builds_manifest_is_refused_as_invalid_and_asks_for_no_host_upgrade()
    {
        var install = Path.Combine(root, "listed", "1.0.0");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{TypeId}}","version":"1.0.0","dllAssetName":"A.dll","builds":[{"runtime":"net10.0","dllAssetName":"A.dll"}]}""");
        var manager = Manager(installed: InstalledUnderRoot(HostRuntimeVersion.Current));

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("invalid_manifest");
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull("no host upgrade cures an unreadable manifest");
        manager.GetHealthSnapshot(instanceId).FaultedReason.Should().Be("invalid_manifest");
    }

    [Fact]
    public async Task A_floor_a_host_upgrade_cures_asks_for_the_upgrade()
    {
        paths.Resolve(TypeId).Returns(RefusedFor(NewerSdk));
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.UpgradeHostCures.Should().BeTrue();
        manager.GetHostUpgradeRequired(instanceId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_missing_floor_asks_for_no_upgrade()
    {
        paths.Resolve(TypeId).Returns(RefusedFor(null));
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.UpgradeHostCures.Should().BeFalse();
        manager.GetHostUpgradeRequired(instanceId).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_type_selection_asks_for_the_upgrade_only_when_one_cures_it(bool upgradeCures)
    {
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledEntry, "1.0.0", false));
        types.FactoryAt(TypeId, InstalledEntry).Returns(
            new PooledTypeSelection.Refused("sdk_too_old", "the plugin needs a newer SDK", RepeatsOnBoot: true) { UpgradeHostCures = upgradeCures });
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.UpgradeHostCures.Should().Be(upgradeCures);
        (manager.GetHostUpgradeRequired(instanceId) is not null).Should().Be(upgradeCures);
    }

    [Fact]
    public async Task A_start_cancelled_before_it_begins_is_a_cancellation_and_writes_nothing()
    {
        var manager = Manager();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var result = await manager.StartInstanceWithResultAsync(instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
        records.Get(instanceId).Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_start_while_the_host_stops_is_refused_as_stopping_and_changes_nothing()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var manager = Manager(lifetime: lifetime);
        await stopping.CancelAsync();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Refused(RefusalKind.Stopping));
        records.Get(instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task Reloading_an_instance_no_pool_runs_answers_gone()
    {
        var manager = Manager();

        var result = await manager.ReloadPluginInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Gone());
        await manager.Invoking(m => m.ReloadPluginInstanceAsync(instanceId, default)).Should().ThrowAsync<PluginInstanceNotRunningException>();
    }

    [Fact]
    public async Task Stopping_an_instance_that_was_never_refused_writes_no_record()
    {
        await Manager().StopInstanceAsync(instanceId, default);

        records.Get(instanceId).Should().BeNull();
    }

    [Fact]
    public async Task Stopping_a_refused_instance_ends_its_fault()
    {
        var manager = Manager();
        await manager.StartInstanceWithResultAsync(instanceId, default);

        await manager.StopInstanceAsync(instanceId, default);

        manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
    }

    private static Task SettleAsync(PluginInstanceManager manager, params (Guid Id, bool Enabled)[] committed) =>
        ((IPluginInstanceRefusals)manager).SettleAsync(
            committed.ToDictionary(row => row.Id, row => new PluginInstanceRowState(TypeId, row.Enabled, 1)), CancellationToken.None);

    [Fact]
    public async Task A_committed_enabled_instance_that_no_pool_can_run_stands_faulted()
    {
        var manager = Manager();

        await SettleAsync(manager, (instanceId, true));

        ((IPluginFaultSnapshot)manager).Faulted().Should().ContainSingle(fault => fault.InstanceId == instanceId)
            .Which.Message.Should().Contain("is not loaded");
    }

    [Fact]
    public async Task A_refused_instance_whose_type_comes_into_a_pool_stops_reading_faulted()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));
        pooled.Owns(instanceId).Returns(true);

        await SettleAsync(manager, (instanceId, true));

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_instance_whose_row_is_disabled_stops_reading_faulted()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));

        await SettleAsync(manager, (instanceId, false));

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
    }

    [Fact]
    public async Task A_refused_instance_whose_row_is_gone_is_forgotten()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));

        await SettleAsync(manager);

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId).Should().BeNull();
    }
}
