using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolOutputPluginLocatorTests
{
    private const string FixtureType = "pool-fixture";
    private const string RepairType = "pool-fixture-repair";
    private const string BareType = "pool-fixture-bare";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task The_locator_returns_the_live_output_instances_of_the_caller_s_plugin_type()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = await StartedAsync(rig, FixtureType);
        var second = await StartedAsync(rig, FixtureType);
        var locator = new PoolOutputPluginLocator(rig.Host, FixtureType);

        var found = locator.GetOutputPlugins();

        found.Select(entry => entry.InstanceId).Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task An_instance_of_another_plugin_type_is_never_returned()
    {
        await using var rig = await PoolRig.StartAsync();
        var own = await StartedAsync(rig, FixtureType);
        var other = await StartedAsync(rig, RepairType);

        var ofFixture = new PoolOutputPluginLocator(rig.Host, FixtureType).GetOutputPlugins();
        var ofRepair = new PoolOutputPluginLocator(rig.Host, RepairType).GetOutputPlugins();

        ofFixture.Select(entry => entry.InstanceId).Should().Equal(own);
        ofRepair.Select(entry => entry.InstanceId).Should().Equal(other);
    }

    [Fact]
    public async Task An_instance_that_is_not_an_output_plugin_is_not_returned()
    {
        await using var rig = await PoolRig.StartAsync();
        await StartedAsync(rig, BareType);

        new PoolOutputPluginLocator(rig.Host, BareType).GetOutputPlugins().Should().BeEmpty();
    }

    [Fact]
    public async Task A_stopped_or_disposed_instance_is_not_returned_at_the_next_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var stopped = await StartedAsync(rig, FixtureType);
        var disposed = await StartedAsync(rig, FixtureType);
        var running = await StartedAsync(rig, FixtureType);
        var locator = new PoolOutputPluginLocator(rig.Host, FixtureType);
        locator.GetOutputPlugins().Should().HaveCount(3);

        await rig.StopInstanceAsync(stopped).WaitAsync(HangGuard);
        locator.GetOutputPlugins().Select(entry => entry.InstanceId).Should().BeEquivalentTo([disposed, running]);

        await rig.DisposeInstanceAsync(disposed).WaitAsync(HangGuard);
        locator.GetOutputPlugins().Select(entry => entry.InstanceId).Should().Equal(running);
    }

    [Fact]
    public async Task An_instance_whose_stop_is_still_running_is_not_returned()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var release = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-stop");
        var id = Guid.NewGuid();
        await Guarded.For(rig.CreateAsync(rig.CreateRequest(id, probe, ("stop", "block:" + release))), "the create");
        await Guarded.For(rig.StartInstanceAsync(id), "the start");
        var locator = new PoolOutputPluginLocator(rig.Host, FixtureType);
        var stopping = rig.StopInstanceAsync(id);
        try
        {
            await probe.WaitForLineAsync("stopping");
            locator.GetOutputPlugins().Should().BeEmpty();
        }
        finally
        {
            await File.WriteAllTextAsync(release, "go");
        }

        await Guarded.For(stopping, "the stop to end");
    }

    [Fact]
    public async Task The_returned_object_is_the_plugin_itself()
    {
        await using var rig = await PoolRig.StartAsync();
        await StartedAsync(rig, FixtureType);

        var plugin = new PoolOutputPluginLocator(rig.Host, FixtureType).GetOutputPlugins().Single().Plugin;

        plugin.GetType().FullName.Should().Be("PluginForPool.PoolFixturePlugin");
        plugin.Should().BeAssignableTo<INotificationSink>();
    }

    [Fact]
    public async Task A_type_scope_and_an_instance_both_resolve_the_locator_without_a_grant()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = await StartedAsync(rig, FixtureType);
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding).WaitAsync(HangGuard);

        var fromInstance = rig.Host.HostServicesOf(id)!.TryGet<IOutputPluginLocator>();
        var fromScope = rig.Types.HostServicesOf(binding)!.TryGet<IOutputPluginLocator>();

        fromInstance.Should().NotBeNull();
        fromScope.Should().NotBeNull();
        fromInstance!.GetOutputPlugins().Select(entry => entry.InstanceId).Should().Equal(id);
        fromScope!.GetOutputPlugins().Select(entry => entry.InstanceId).Should().Equal(id);
    }

    private static async Task<Guid> StartedAsync(PoolRig rig, string pluginTypeId)
    {
        var id = Guid.NewGuid();
        var request = rig.CreateRequest(id);
        await rig.CreateAsync(request with { Grant = request.Grant with { PluginTypeId = pluginTypeId } }).WaitAsync(HangGuard);
        await rig.StartInstanceAsync(id).WaitAsync(HangGuard);
        return id;
    }
}
