using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstanceContractsTests
{
    private static readonly Guid Actor = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");

        full.Plugin.TryGetCapability<IPluginViewProvider>().Should().BeOfType<PooledViewProvider>();
        full.Plugin.TryGetCapability<IPluginNavigationProvider>().Should().BeOfType<PooledNavigationProvider>();
        full.Plugin.TryGetCapability<IPluginDiagnostics>().Should().BeOfType<PooledDiagnostics>();
        full.Plugin.TryGetCapability<IPluginDiagnosticsView>().Should().BeOfType<PooledDiagnosticsView>();
        full.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>().Should().BeOfType<PooledSourceRemovalHandler>();
        bare.Plugin.TryGetCapability<IPluginViewProvider>().Should().BeNull();
        bare.Plugin.TryGetCapability<IPluginNavigationProvider>().Should().BeNull();
        bare.Plugin.TryGetCapability<IPluginDiagnostics>().Should().BeNull();
        bare.Plugin.TryGetCapability<IPluginDiagnosticsView>().Should().BeNull();
        bare.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>().Should().BeNull();
    }

    [Fact]
    public async Task A_copy_that_is_not_started_answers_no_proxy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();

        instance.Plugin.TryGetCapability<IPluginViewProvider>().Should().BeNull();
        instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>().Should().BeNull();
    }

    [Fact]
    public async Task The_same_proxy_object_is_answered_on_every_lookup_of_a_started_copy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);

        instance.Plugin.TryGetCapability<IPluginViewProvider>().Should().BeSameAs(instance.Plugin.TryGetCapability<IPluginViewProvider>());
        instance.Plugin.TryGetCapability<IPluginNavigationProvider>().Should().BeSameAs(instance.Plugin.TryGetCapability<IPluginNavigationProvider>());
        instance.Plugin.TryGetCapability<IPluginDiagnostics>().Should().BeSameAs(instance.Plugin.TryGetCapability<IPluginDiagnostics>());
        instance.Plugin.TryGetCapability<IPluginDiagnosticsView>().Should().BeSameAs(instance.Plugin.TryGetCapability<IPluginDiagnosticsView>());
        instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>().Should().BeSameAs(instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>());
    }

    [Fact]
    public async Task Views_and_navigation_come_from_the_menu_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;
        var navigation = instance.Plugin.TryGetCapability<IPluginNavigationProvider>()!;

        var listed = views.Views;
        var entries = navigation.NavigationEntries;

        listed.Should().ContainSingle().Which.ViewId.Should().Be("status");
        entries.Should().ContainSingle().Which.ViewId.Should().Be("status");
        entries.Single().Label.Should().StartWith("Status ");
        rig.Calls.Targets.Should().NotContain([ViewTargets.Build, DiagnosticsTargets.Collect, DiagnosticsTargets.View]);
    }

    [Fact]
    public async Task A_menu_without_views_or_navigation_lists_none()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("views-mode", "throw"), ("navigation-mode", "throw"));

        instance.Plugin.TryGetCapability<IPluginViewProvider>()!.Views.Should().BeEmpty();
        instance.Plugin.TryGetCapability<IPluginNavigationProvider>()!.NavigationEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task Menu_texts_are_cut_to_the_limit_for_the_code_that_logs_them()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("menu-label", "huge"));

        instance.Plugin.TryGetCapability<IPluginViewProvider>()!.Views.Single().Label.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        instance.Plugin.TryGetCapability<IPluginNavigationProvider>()!.NavigationEntries.Single().Label.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_view_is_built_through_the_pool_and_may_opt_out()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;

        var content = await views.BuildViewAsync("status", CancellationToken.None).GuardedAsync("the view build");
        var none = await views.BuildViewAsync("none", CancellationToken.None).GuardedAsync("the opted-out view build");

        content.Should().Be(new PluginViewContent("Markdown", "status"));
        none.Should().BeNull();
        rig.Calls.RequestsTo<ViewBuildRequest>(ViewTargets.Build).Select(request => (request.InstanceId, request.ViewId))
            .Should().Equal((instance.InstanceId, "status"), (instance.InstanceId, "none"));
        rig.Calls.OwnersOf(ViewTargets.Build).Should().OnlyContain(owner => owner == PoolOwners.Instance(instance.InstanceId));
    }

    [Fact]
    public async Task A_view_build_that_fails_in_the_plugin_throws_the_plugin_failure()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;

        var build = () => views.BuildViewAsync("throw", CancellationToken.None);

        var failure = (await build.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task A_cancelled_view_build_cancels_the_pool_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;
        using var cancel = new CancellationTokenSource();

        var building = views.BuildViewAsync("wait", cancel.Token);
        await probe.WaitForLineAsync("view-waiting").GuardedAsync("the plugin to start the view");
        await cancel.CancelAsync();

        await building.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        await probe.WaitForLineAsync("view-cancelled").GuardedAsync("the plugin to see the cancellation");
    }

    [Fact]
    public async Task Diagnostics_are_collected_through_the_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;

        var values = await diagnostics.CollectAsync(CancellationToken.None).GuardedAsync("the diagnostics collection");

        values.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("fixture", true));
    }

    [Fact]
    public async Task Nested_diagnostics_values_reach_the_service_as_dictionaries_and_lists()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("diagnostics", "nested"));
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;

        var values = await diagnostics.CollectAsync(CancellationToken.None).GuardedAsync("the diagnostics collection");

        var outer = values["outer"].Should().BeOfType<Dictionary<string, object?>>().Subject;
        var items = outer["items"].Should().BeOfType<List<object?>>().Subject;
        items.Single().Should().BeOfType<Dictionary<string, object?>>();
    }

    [Fact]
    public async Task A_nested_secret_key_of_a_pooled_instance_s_diagnostics_is_redacted_as_in_process()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("diagnostics", "nested"));
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;

        var values = await diagnostics.CollectAsync(CancellationToken.None).GuardedAsync("the diagnostics collection");
        var redacted = PluginDiagnosticsService.RedactCustomData(values);

        var outer = (IReadOnlyDictionary<string, object?>)redacted["outer"]!;
        outer["apiKey"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        var item = (IReadOnlyDictionary<string, object?>)((IEnumerable<object?>)outer["items"]!).Single()!;
        item["password"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        item["name"].Should().Be("kept");
    }

    [Fact]
    public async Task A_diagnostics_answer_over_the_frame_throws_response_too_large()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("diagnostics", "huge"));
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;

        var collect = () => diagnostics.CollectAsync(CancellationToken.None);

        (await collect.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task A_diagnostics_value_json_cannot_write_is_refused_naming_its_key()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("diagnostics", "unwritable"));
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;

        var collect = () => diagnostics.CollectAsync(CancellationToken.None);

        var failure = (await collect.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("'broken'");
    }

    [Fact]
    public async Task The_diagnostics_view_is_built_through_the_pool_and_may_opt_out()
    {
        await using var rig = await PooledRig.StartAsync();
        var shown = await StartedAsync(rig);
        var hidden = await StartedAsync(rig, ("diagnostics-view", "none"));

        var view = await shown.Plugin.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).GuardedAsync("the view");
        var none = await hidden.Plugin.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).GuardedAsync("the opted-out view");

        view.Should().Be(new DiagnosticsViewDescriptor("Markdown", "fixture"));
        none.Should().BeNull();
    }

    [Fact]
    public async Task A_removal_is_described_through_the_async_member_and_the_synchronous_one_says_nothing()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var handler = instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!;

        var text = await ((IAsyncSourceRemovalDescriber)handler).DescribeAsync("src-1", CancellationToken.None).GuardedAsync("the description");

        text.Should().Be("Removes src-1");
        handler.DescribeSourceRemoval("src-1").Should().BeNull();
        rig.Calls.CountOf(RemovalTargets.Describe).Should().Be(1);
    }

    [Fact]
    public async Task A_removal_is_delivered_through_the_pool_with_its_sources_and_actor()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var handler = instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!;

        await handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(["a", "b"], ["c"], Actor), CancellationToken.None).GuardedAsync("the delivery");

        probe.Lines().Should().Contain($"removed:a,b|c|{Actor}");
    }

    [Fact]
    public async Task The_calls_carry_the_deadline_of_their_caller_s_bound_and_the_default_collect_bound_is_three_seconds()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;
        var handler = instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!;

        await views.BuildViewAsync("status", CancellationToken.None).GuardedAsync("the view build");
        await instance.Plugin.TryGetCapability<IPluginDiagnostics>()!.CollectAsync(CancellationToken.None).GuardedAsync("the collection");
        await instance.Plugin.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).GuardedAsync("the diagnostics view");
        await ((IAsyncSourceRemovalDescriber)handler).DescribeAsync("src-1", CancellationToken.None).GuardedAsync("the description");
        await handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(["a"], [], null), CancellationToken.None).GuardedAsync("the delivery");

        var collectBound = PooledDeadlines.Over(TimeSpan.FromSeconds(3));
        rig.Calls.OptionsOf(ViewTargets.Build).Single().Deadline.Should().Be(collectBound);
        rig.Calls.OptionsOf(DiagnosticsTargets.Collect).Single().Deadline.Should().Be(collectBound);
        rig.Calls.OptionsOf(DiagnosticsTargets.View).Single().Deadline.Should().Be(collectBound);
        rig.Calls.OptionsOf(RemovalTargets.Describe).Single().Deadline.Should().Be(PooledDeadlines.Over(SourceRemovalNotifier.DescribeBound));
        rig.Calls.OptionsOf(RemovalTargets.Removed).Single().Deadline.Should().Be(PooledDeadlines.Over(SourceRemovalNotifier.DeliveryBound));
    }

    [Fact]
    public async Task An_operator_s_longer_collect_timeout_reaches_the_pool_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var operatorBound = TimeSpan.FromSeconds(45);
        var factory = new PooledPluginFactory(
            rig.Descriptor,
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            "sha",
            rig.Replicas,
            new PoolCalls(() => rig.Replicas),
            rig.Bindings,
            rig.Time,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            operatorBound);
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);
        await plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");

        await plugin.TryGetCapability<IPluginViewProvider>()!.BuildViewAsync("status", CancellationToken.None).GuardedAsync("the view build");
        await plugin.TryGetCapability<IPluginDiagnostics>()!.CollectAsync(CancellationToken.None).GuardedAsync("the collection");
        await plugin.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).GuardedAsync("the diagnostics view");

        var expected = operatorBound + PooledDeadlines.Slack;
        expected.Should().BeGreaterThan(PoolDeadlines.Call);
        rig.Calls.OptionsOf(ViewTargets.Build).Single().Deadline.Should().Be(expected);
        rig.Calls.OptionsOf(DiagnosticsTargets.Collect).Single().Deadline.Should().Be(expected);
        rig.Calls.OptionsOf(DiagnosticsTargets.View).Single().Deadline.Should().Be(expected);
    }

    [Fact]
    public async Task After_a_pool_loss_every_proxy_fails_pool_not_running_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var views = instance.Plugin.TryGetCapability<IPluginViewProvider>()!;
        var diagnostics = instance.Plugin.TryGetCapability<IPluginDiagnostics>()!;
        var diagnosticsView = instance.Plugin.TryGetCapability<IPluginDiagnosticsView>()!;
        var handler = instance.Plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!;
        await rig.LoseReplica();
        var before = rig.Calls.Targets.Count;

        var calls = new Func<Task>[]
        {
            () => views.BuildViewAsync("status", CancellationToken.None),
            () => diagnostics.CollectAsync(CancellationToken.None),
            () => diagnosticsView.BuildViewAsync(CancellationToken.None),
            () => ((IAsyncSourceRemovalDescriber)handler).DescribeAsync("src-1", CancellationToken.None),
            () => handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(["a"], [], null), CancellationToken.None),
        };

        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        }

        rig.Calls.Targets.Should().HaveCount(before);
        views.Views.Should().ContainSingle();
    }
}
