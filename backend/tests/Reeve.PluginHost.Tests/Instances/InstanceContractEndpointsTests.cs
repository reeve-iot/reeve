using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class InstanceContractEndpointsTests
{
    private static readonly Guid Actor = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");

    public static TheoryData<string> Targets => new(
        ViewTargets.Build,
        DiagnosticsTargets.Collect,
        DiagnosticsTargets.View,
        RemovalTargets.Describe,
        RemovalTargets.Removed,
        InstanceRemovalTargets.Describe,
        InstanceRemovalTargets.Removing);

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile? probe = null, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, config));
        return instance;
    }

    private static Task<ViewAnswer> BuildViewAsync(PoolRig rig, Guid instance, string viewId, CancellationToken cancellationToken = default) =>
        rig.CallAsync(ViewTargets.Build, new ViewBuildRequest(instance, viewId), PoolPluginJson.Default.ViewBuildRequest, PoolPluginJson.Default.ViewAnswer, null, cancellationToken);

    private static Task<DiagnosticsData> CollectAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(DiagnosticsTargets.Collect, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.DiagnosticsData, null, CancellationToken.None);

    private static Task<DiagnosticsViewAnswer> DiagnosticsViewAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(DiagnosticsTargets.View, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.DiagnosticsViewAnswer, null, CancellationToken.None);

    private static Task<RemovalNotice> DescribeAsync(PoolRig rig, Guid instance, string sourceId) =>
        rig.CallAsync(RemovalTargets.Describe, new RemovalDescribeRequest(instance, sourceId), PoolPluginJson.Default.RemovalDescribeRequest, PoolPluginJson.Default.RemovalNotice, null, CancellationToken.None);

    private static Task<PoolEmpty> RemovedAsync(PoolRig rig, Guid instance, string[] removed, string[] remaining, Guid? actor) =>
        rig.CallAsync(
            RemovalTargets.Removed,
            new SourcesRemovedRequest(instance, removed, remaining, actor),
            PoolPluginJson.Default.SourcesRemovedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            CancellationToken.None);

    private static Task<RemovalNotice> DescribeInstanceRemovalAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(InstanceRemovalTargets.Describe, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.RemovalNotice, null, CancellationToken.None);

    private static Task<PoolEmpty> InstanceRemovingAsync(PoolRig rig, Guid instance, CancellationToken cancellationToken = default) =>
        rig.CallAsync(InstanceRemovalTargets.Removing, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, null, cancellationToken);

    [Fact]
    public async Task A_view_is_built_by_the_instance()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var answer = await Guarded.For(BuildViewAsync(rig, instance, "status"), "the view build");

        answer.Content.Should().Be(new Reeve.PluginAbstractions.Views.PluginViewContent("Markdown", "status"));
    }

    [Fact]
    public async Task A_view_the_plugin_opts_out_of_is_answered_without_content()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var answer = await Guarded.For(BuildViewAsync(rig, instance, "none"), "the view build");

        answer.Content.Should().BeNull();
    }

    [Fact]
    public async Task A_view_build_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => BuildViewAsync(rig, instance, "throw"));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("view refused");
    }

    [Fact]
    public async Task A_view_build_is_cancelled_with_the_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);
        using var cancel = new CancellationTokenSource();

        var call = BuildViewAsync(rig, instance, "wait", cancel.Token);
        await Guarded.For(probe.WaitForLineAsync("view-waiting"), "the plugin to start the view");
        await cancel.CancelAsync();
        var act = () => call;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        await Guarded.For(probe.WaitForLineAsync("view-cancelled"), "the plugin to see the cancellation");
    }

    [Fact]
    public async Task Diagnostics_are_collected_as_json_values()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var answer = await Guarded.For(CollectAsync(rig, instance), "the diagnostics collection");

        answer.Values.Should().ContainSingle().Which.Key.Should().Be("fixture");
        answer.Values["fixture"].ValueKind.Should().Be(JsonValueKind.True);
    }

    [Fact]
    public async Task Nested_diagnostics_values_cross_as_objects_and_arrays()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("diagnostics", "nested"));

        var answer = await Guarded.For(CollectAsync(rig, instance), "the diagnostics collection");

        var outer = answer.Values["outer"];
        outer.GetProperty("apiKey").GetString().Should().Be("nested-secret");
        outer.GetProperty("items")[0].GetProperty("password").GetString().Should().Be("listed-secret");
        outer.GetProperty("items")[0].GetProperty("name").GetString().Should().Be("kept");
    }

    [Fact]
    public async Task A_diagnostics_value_json_cannot_write_is_refused_naming_its_key()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("diagnostics", "unwritable"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CollectAsync(rig, instance));

        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("'broken'").And.Contain("System.Action");
        failure.Message.Should().NotContain("fine");
    }

    [Fact]
    public async Task A_diagnostics_value_whose_getter_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("diagnostics", "getter-throws"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CollectAsync(rig, instance));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("diagnostics getter refused");
    }

    [Fact]
    public async Task A_diagnostics_answer_over_the_frame_is_refused_as_too_large()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("diagnostics", "huge"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CollectAsync(rig, instance));

        failure.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task A_diagnostics_collection_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("diagnostics", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CollectAsync(rig, instance));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("diagnostics refused");
    }

    [Fact]
    public async Task The_diagnostics_view_is_built_by_the_instance_and_may_opt_out()
    {
        await using var rig = await PoolRig.StartAsync();
        var shown = await CreatedAsync(rig);
        var hidden = await CreatedAsync(rig, null, ("diagnostics-view", "none"));

        var view = await Guarded.For(DiagnosticsViewAsync(rig, shown), "the diagnostics view");
        var none = await Guarded.For(DiagnosticsViewAsync(rig, hidden), "the opted-out diagnostics view");

        view.View.Should().Be(new Reeve.PluginAbstractions.Diagnostics.DiagnosticsViewDescriptor("Markdown", "fixture"));
        none.View.Should().BeNull();
    }

    [Fact]
    public async Task A_removal_is_described_by_the_instance()
    {
        await using var rig = await PoolRig.StartAsync();
        var plain = await CreatedAsync(rig);
        var silent = await CreatedAsync(rig, null, ("describe", "none"));

        var text = await Guarded.For(DescribeAsync(rig, plain, "src-1"), "the removal description");
        var none = await Guarded.For(DescribeAsync(rig, silent, "src-1"), "the silent removal description");

        text.Text.Should().Be("Removes src-1");
        none.Text.Should().BeNull();
    }

    [Fact]
    public async Task A_removal_description_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("describe", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => DescribeAsync(rig, instance, "src-1"));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task A_removal_is_delivered_to_the_instance_with_its_sources_and_actor()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await Guarded.For(RemovedAsync(rig, instance, ["a", "b"], ["c"], Actor), "the removal delivery");
        await Guarded.For(RemovedAsync(rig, instance, ["d"], [], null), "the unattributed removal delivery");

        probe.Lines().Where(line => line.StartsWith("removed:", StringComparison.Ordinal)).Should().Equal($"removed:a,b|c|{Actor}", "removed:d||");
    }

    [Fact]
    public async Task The_deletion_of_an_instance_is_described_by_it_or_not_at_all()
    {
        await using var rig = await PoolRig.StartAsync();
        var speaking = await CreatedAsync(rig, null, ("instance-notice", "Also unpairs the bridge."));
        var silent = await CreatedAsync(rig);

        var text = await Guarded.For(DescribeInstanceRemovalAsync(rig, speaking), "the description of the deletion");
        var none = await Guarded.For(DescribeInstanceRemovalAsync(rig, silent), "the silent description of the deletion");

        text.Text.Should().Be("Also unpairs the bridge.");
        none.Text.Should().BeNull();
    }

    [Fact]
    public async Task An_instance_told_of_its_deletion_answers_once_it_released_what_it_registered()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe);

        await Guarded.For(InstanceRemovingAsync(rig, instance), "the notice of the deletion");

        probe.Lines().Where(line => line.StartsWith("instance-", StringComparison.Ordinal)).Should().Equal("instance-removing", "instance-released");
    }

    [Fact]
    public async Task An_instance_that_fails_to_release_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("instance-removing", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => InstanceRemovingAsync(rig, instance));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        Task call = target switch
        {
            ViewTargets.Build => BuildViewAsync(rig, bare, "status"),
            DiagnosticsTargets.Collect => CollectAsync(rig, bare),
            DiagnosticsTargets.View => DiagnosticsViewAsync(rig, bare),
            RemovalTargets.Describe => DescribeAsync(rig, bare, "src-1"),
            InstanceRemovalTargets.Describe => DescribeInstanceRemovalAsync(rig, bare),
            InstanceRemovalTargets.Removing => InstanceRemovingAsync(rig, bare),
            _ => RemovedAsync(rig, bare, ["a"], [], null),
        };

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => call);
        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var missing = Guid.NewGuid();

        Task call = target switch
        {
            ViewTargets.Build => BuildViewAsync(rig, missing, "status"),
            DiagnosticsTargets.Collect => CollectAsync(rig, missing),
            DiagnosticsTargets.View => DiagnosticsViewAsync(rig, missing),
            RemovalTargets.Describe => DescribeAsync(rig, missing, "src-1"),
            InstanceRemovalTargets.Describe => DescribeInstanceRemovalAsync(rig, missing),
            InstanceRemovalTargets.Removing => InstanceRemovingAsync(rig, missing),
            _ => RemovedAsync(rig, missing, ["a"], [], null),
        };

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => call);
        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }
}
