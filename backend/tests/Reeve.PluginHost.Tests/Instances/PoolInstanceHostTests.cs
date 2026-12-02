using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class PoolInstanceHostTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Create_answers_the_capabilities_of_the_created_plugin()
    {
        await using var rig = await PoolRig.StartAsync();

        var answer = await rig.CreateAsync(rig.CreateRequest(Guid.NewGuid()));

        answer.Capabilities.Should().Be(new InstanceCapabilities(true, true, true, true, true));
    }

    [Fact]
    public async Task Describe_answers_the_descriptor_of_the_type()
    {
        await using var rig = await PoolRig.StartAsync();

        var descriptor = await rig.CallAsync(
            PluginTargets.Describe,
            new DescribeTypeRequest(rig.CreateRequest(Guid.NewGuid()).AssemblyPath, "pool-fixture"),
            PoolPluginJson.Default.DescribeTypeRequest,
            PoolPluginJson.Default.PluginTypeDescriptor,
            null,
            CancellationToken.None);

        descriptor.PluginTypeId.Should().Be("pool-fixture");
        descriptor.DisplayName.Should().Be("Pool fixture");
    }

    [Fact]
    public async Task Start_answers_the_plugins_health()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("health", "Degraded")));

        var report = await rig.StartInstanceAsync(id);

        report.Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_start_that_throws_fails_with_the_plugins_message()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("start", "throw")));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.StartInstanceAsync(id));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Be("InvalidOperationException: start refused");
    }

    [Fact]
    public async Task A_second_create_of_a_live_instance_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(rig.CreateRequest(id)));

        failure.Code.Should().Be(PluginCallCodes.InstanceExists);
    }

    [Fact]
    public async Task A_create_is_refused_while_an_abandoned_start_of_the_same_instance_still_runs()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var request = rig.CreateRequest(id, probe, ("start", "hang"));
        await rig.CreateAsync(request);
        using var cancellation = new CancellationTokenSource();
        var start = rig.StartInstanceAsync(id, cancellation.Token);
        await probe.WaitForLineAsync("starting");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        await rig.DisposeInstanceAsync(id);
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
    }

    [Fact]
    public async Task A_create_is_refused_while_a_start_that_was_never_cancelled_still_runs_after_the_instance_was_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var request = rig.CreateRequest(id, probe, ("start", "hang"));
        await rig.CreateAsync(request);
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");

        await rig.DisposeInstanceAsync(id);
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        start.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_create_is_refused_while_an_earlier_abandoned_call_still_runs_after_a_later_one_ended()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var request = rig.CreateRequest(id, probe, ("start", "hang"), ("dispose", "wait:" + releaseDispose));
        await rig.CreateAsync(request);
        using var startCancellation = new CancellationTokenSource();
        var start = rig.StartInstanceAsync(id, startCancellation.Token);
        await probe.WaitForLineAsync("starting");
        await startCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        using var disposeCancellation = new CancellationTokenSource();
        var dispose = rig.DisposeInstanceAsync(id, disposeCancellation.Token);
        await probe.WaitForLineAsync("disposing");
        await disposeCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispose);

        await File.WriteAllTextAsync(releaseDispose, "go");
        await probe.WaitForLineAsync("disposed");
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
    }

    [Fact]
    public async Task A_dispose_during_a_create_waits_for_it_and_disposes_the_created_instance()
    {
        WeakReference? tracked = null;
        await using var rig = await PoolRig.StartAsync(context => tracked ??= new WeakReference(context));
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseCreate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-create");
        var held = rig.CreateRequest(id, probe, ("create", "wait:" + releaseCreate));
        var create = rig.CreateAsync(held);
        await probe.WaitForLineAsync("creating");

        var dispose = rig.DisposeInstanceAsync(id);
        var second = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(held));
        await File.WriteAllTextAsync(releaseCreate, "go");
        await create;
        await dispose;

        second.Code.Should().Be(PluginCallCodes.InstanceExists);
        probe.Lines().Should().Contain("disposed").And.NotContain("started");
        for (var attempt = 0; attempt < 20 && tracked!.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        tracked!.IsAlive.Should().BeFalse();
        var recreated = await rig.CreateAsync(rig.CreateRequest(id));
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task A_create_is_refused_while_a_start_that_blocks_before_its_first_await_still_runs()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var request = rig.CreateRequest(id, probe, ("start", "block:" + releaseStart));
        await rig.CreateAsync(request);
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");

        await rig.DisposeInstanceAsync(id);
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));
        await File.WriteAllTextAsync(releaseStart, "go");
        await start;
        var recreated = await rig.CreateAsync(request);

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task A_start_that_arrives_after_dispose_began_is_refused_and_never_reaches_the_plugin()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("dispose", "wait:" + releaseDispose)));
        var dispose = rig.DisposeInstanceAsync(id);
        await probe.WaitForLineAsync("disposing");

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.StartInstanceAsync(id));
        await File.WriteAllTextAsync(releaseDispose, "go");
        await dispose;

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        probe.Lines().Should().NotContain("starting").And.NotContain(line => line.StartsWith("started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instance_whose_creation_ends_after_shutdown_began_is_stopped_and_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseCreate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-create");
        var create = rig.CreateAsync(rig.CreateRequest(id, probe, ("create", "wait:" + releaseCreate)));
        await probe.WaitForLineAsync("creating");

        var stopping = rig.Host.StopAllAsync(CancellationToken.None);
        await File.WriteAllTextAsync(releaseCreate, "go");
        await create;
        await stopping;

        probe.Lines().Should().Contain(["stopped", "disposed"]);
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.HealthAsync(id));
        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        var refused = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(rig.CreateRequest(id)));
        refused.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task Health_of_an_unknown_instance_is_refused()
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.HealthAsync(Guid.NewGuid()));

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_hung_health_getter_is_entered_once_for_many_requests()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("health", "hang")));
        var deadline = TimeSpan.FromSeconds(2);

        var calls = Enumerable.Range(0, 3).Select(_ => rig.HealthAsync(id, deadline)).ToList();
        await probe.WaitForLineAsync("health");
        rig.Pair.TimeA.Advance(deadline);

        foreach (var call in calls)
        {
            var failure = await Assert.ThrowsAsync<PoolCallException>(() => call);
            failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        }

        probe.Lines().Count(line => line == "health").Should().Be(1);
    }

    [Fact]
    public async Task Dispose_of_an_unknown_instance_answers()
    {
        await using var rig = await PoolRig.StartAsync();

        var answer = await rig.DisposeInstanceAsync(Guid.NewGuid());

        answer.Should().NotBeNull();
    }

    [Fact]
    public async Task Dispose_unloads_the_instances_load_context()
    {
        WeakReference? tracked = null;
        await using var rig = await PoolRig.StartAsync(context => tracked = new WeakReference(context));

        await CreateStartAndDisposeAsync(rig);

        for (var attempt = 0; attempt < 20 && tracked!.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        tracked!.IsAlive.Should().BeFalse();
    }

    [Fact]
    public async Task Instances_are_stopped_within_the_shutdown_budget_when_the_session_ends()
    {
        await using var rig = await PoolRig.StartAsync();
        var hangingProbe = rig.NewProbe();
        var quietProbe = rig.NewProbe();
        var hanging = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(hanging, hangingProbe, ("stop", "hang")));
        await rig.CreateAsync(rig.CreateRequest(quiet, quietProbe));
        await rig.StartInstanceAsync(hanging);
        await rig.StartInstanceAsync(quiet);
        await rig.Pair.StopAAsync();

        var stopping = rig.Host.StopAllAsync(CancellationToken.None);
        await quietProbe.WaitForLineAsync("disposed");
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget);

        stopping.IsCompleted.Should().BeFalse();
        rig.HostTime.Advance(PoolInstanceHost.ShutdownBudget);
        await stopping.WaitAsync(HangGuard);
        quietProbe.Lines().Should().Contain(["stopped", "disposed"]);
    }

    [Fact]
    public async Task Two_instances_of_one_type_do_not_share_statics()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(first, null, ("emit", "log")));
        await rig.CreateAsync(rig.CreateRequest(second, null, ("emit", "log")));

        await rig.StartInstanceAsync(first);
        await rig.StartInstanceAsync(second);
        await rig.WaitForLogAsync("fixture instance 1", 2);

        rig.LogMessages().Where(message => message.StartsWith("fixture instance", StringComparison.Ordinal))
            .Should().Equal("fixture instance 1", "fixture instance 1");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CreateStartAndDisposeAsync(PoolRig rig)
    {
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id));
        await rig.StartInstanceAsync(id);
        await rig.StopInstanceAsync(id);
        await rig.DisposeInstanceAsync(id);
    }
}
