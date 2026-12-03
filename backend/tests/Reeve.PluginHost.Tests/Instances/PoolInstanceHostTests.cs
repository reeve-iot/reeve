using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol;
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

        answer.Capabilities.Should().Be(new InstanceCapabilities(true, true, true, true, true, PeerCalls: false));
    }

    [Fact]
    public async Task Describe_answers_the_descriptor_of_the_type()
    {
        await using var rig = await PoolRig.StartAsync();

        var descriptor = await rig.CallAsync(
            LifecycleTargets.Describe,
            new DescribeTypeRequest(rig.CreateRequest(Guid.NewGuid()).Grant.AssemblyPath, "pool-fixture"),
            PoolPluginJson.Default.DescribeTypeRequest,
            PoolPluginJson.Default.PluginTypeDescriptor,
            null,
            CancellationToken.None);

        descriptor.PluginTypeId.Should().Be("pool-fixture");
        descriptor.Factory!.DisplayName.Should().Be("Pool fixture");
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
    public async Task The_host_services_of_an_instance_are_found_while_it_exists_and_not_after_its_dispose()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        rig.Host.HostServicesOf(id).Should().BeNull();

        await rig.CreateAsync(rig.CreateRequest(id));
        var services = rig.Host.HostServicesOf(id);
        await rig.StartInstanceAsync(id);

        services.Should().NotBeNull();
        rig.Host.HostServicesOf(id).Should().BeSameAs(services);
        rig.Host.HostServicesOf(Guid.NewGuid()).Should().BeNull();

        await rig.DisposeInstanceAsync(id);

        rig.Host.HostServicesOf(id).Should().BeNull();
    }

    [Fact]
    public async Task The_host_services_of_an_instance_are_gone_once_its_dispose_has_begun()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose-services");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("dispose", "wait:" + releaseDispose)));

        var dispose = rig.DisposeInstanceAsync(id);
        await probe.WaitForLineAsync("disposing");

        rig.Host.HostServicesOf(id).Should().BeNull();
        await File.WriteAllTextAsync(releaseDispose, "go");
        await dispose.WaitAsync(HangGuard);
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
        probe.Lines().Should().NotContain("disposed");
    }

    [Fact]
    public async Task A_create_is_refused_while_an_earlier_abandoned_call_still_runs_after_a_later_one_ended()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var request = rig.CreateRequest(id, probe, ("start", "hang"));
        await rig.CreateAsync(request);
        using var startCancellation = new CancellationTokenSource();
        var start = rig.StartInstanceAsync(id, startCancellation.Token);
        await probe.WaitForLineAsync("starting");
        await startCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        await rig.StopInstanceAsync(id);
        await probe.WaitForLineAsync("stopped");

        await rig.DisposeInstanceAsync(id);
        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        probe.Lines().Should().NotContain("disposed");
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
        await create.WaitAsync(HangGuard);
        await dispose.WaitAsync(HangGuard);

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
        var late = await Assert.ThrowsAsync<PoolCallException>(() => start);
        await rig.Host.WhenCopyEnded(id);
        var recreated = await rig.CreateAsync(request);

        failure.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task A_dispose_during_a_running_start_waits_for_the_start_then_stops_and_disposes()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart), ("dispose", "wait:" + releaseDispose)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");

        await rig.DisposeInstanceAsync(id);
        probe.Lines().Should().NotContain("disposing");
        await File.WriteAllTextAsync(releaseStart, "go");
        var late = await Assert.ThrowsAsync<PoolCallException>(() => start);
        await probe.WaitForLineAsync("disposing");
        await File.WriteAllTextAsync(releaseDispose, "go");
        await probe.WaitForLineAsync("disposed");

        late.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "started" or "stopped" or "disposing" or "disposed" or "health")
            .Should().Equal("started", "stopped", "disposing", "disposed");
    }

    [Fact]
    public async Task A_start_that_fails_after_dispose_was_requested_is_disposed_without_a_stop()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "blockthrow:" + releaseStart)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");

        await rig.DisposeInstanceAsync(id);
        await File.WriteAllTextAsync(releaseStart, "go");
        await Assert.ThrowsAsync<PoolCallException>(() => start);
        await rig.Host.WhenCopyEnded(id);

        probe.Lines().Should().Contain("disposed").And.NotContain("stopping").And.NotContain("stopped");
    }

    [Fact]
    public async Task A_create_is_refused_with_previous_copy_running_until_the_deferred_dispose_ended()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var request = rig.CreateRequest(id, probe, ("start", "block:" + releaseStart), ("dispose", "wait:" + releaseDispose));
        await rig.CreateAsync(request);
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");
        await rig.DisposeInstanceAsync(id);

        var whileStarting = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));
        await File.WriteAllTextAsync(releaseStart, "go");
        await Assert.ThrowsAsync<PoolCallException>(() => start);
        await probe.WaitForLineAsync("disposing");
        var whileDisposing = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));
        var health = await Assert.ThrowsAsync<PoolCallException>(() => rig.HealthAsync(id));
        await File.WriteAllTextAsync(releaseDispose, "go");
        await rig.Host.WhenCopyEnded(id);
        var recreated = await rig.CreateAsync(request);

        whileStarting.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        whileDisposing.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        health.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task Shutdown_waits_for_a_deferred_dispose()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");
        await rig.DisposeInstanceAsync(id);

        var stopping = rig.Host.StopAllAsync(CancellationToken.None);
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget);
        stopping.IsCompleted.Should().BeFalse();
        await File.WriteAllTextAsync(releaseStart, "go");
        await stopping.WaitAsync(HangGuard);
        await Assert.ThrowsAsync<PoolCallException>(() => start);

        probe.Lines().Should().Contain(["stopped", "disposed"]);
    }

    [Fact]
    public async Task Shutdown_logs_no_stop_failure_for_a_slot_that_is_not_live()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");
        await rig.DisposeInstanceAsync(id);

        var stopping = rig.Host.StopAllAsync(CancellationToken.None);
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget);
        await File.WriteAllTextAsync(releaseStart, "go");
        await stopping.WaitAsync(HangGuard);
        await Assert.ThrowsAsync<PoolCallException>(() => start);

        rig.Logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_late_stop_that_overruns_is_logged_and_the_instance_is_still_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        var releaseStop = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-stop");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart), ("stop", "block:" + releaseStop)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");
        await rig.DisposeInstanceAsync(id);

        await File.WriteAllTextAsync(releaseStart, "go");
        await probe.WaitForLineAsync("stopping");
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.LateStopBudget);
        rig.HostTime.Advance(PoolInstanceHost.LateStopBudget);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(id.ToString(), StringComparison.Ordinal));
        probe.Lines().Should().NotContain("disposed");
        await File.WriteAllTextAsync(releaseStop, "go");
        await rig.Host.WhenCopyEnded(id);
        await Assert.ThrowsAsync<PoolCallException>(() => start);

        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "stopped" or "disposed")
            .Should().Equal("stopped", "disposed");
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
        await dispose.WaitAsync(HangGuard);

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
        await create.WaitAsync(HangGuard);
        await stopping.WaitAsync(HangGuard);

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
    public async Task Dispose_of_an_unknown_instance_answers_and_leaves_no_slot_behind()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();

        await rig.DisposeInstanceAsync(id);
        var created = await rig.CreateAsync(rig.CreateRequest(id));

        created.Capabilities.Input.Should().BeTrue();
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
    public async Task Dispose_unloads_the_load_context_of_an_instance_whose_own_type_the_host_serialized()
    {
        WeakReference? tracked = null;
        await using var rig = await PoolRig.StartAsync(context => tracked = new WeakReference(context));

        await CreateStartAndDisposeAsync(rig, ("emit", "audit-object"));

        rig.Recorded<AuditRequest>().Should().ContainSingle().Which.Metadata!.Value.GetProperty("reason").GetString().Should().Be("x");
        for (var attempt = 0; attempt < 20 && tracked!.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        tracked!.IsAlive.Should().BeFalse();
    }

    [Fact]
    public async Task A_create_that_fails_after_the_factory_serialized_its_own_type_leaves_no_load_context_alive()
    {
        WeakReference? tracked = null;
        await using var rig = await PoolRig.StartAsync(context => tracked = new WeakReference(context));

        var code = await FailedCreateCodeAsync(rig);

        code.Should().Be(PluginCallCodes.FactoryFailed);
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

    [Fact]
    public async Task A_create_issued_while_a_dispose_runs_is_refused_previous_copy_running_and_succeeds_once_it_ended()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var request = rig.CreateRequest(id, probe, ("dispose", "wait:" + releaseDispose));
        await rig.CreateAsync(request);
        var disposing = rig.DisposeInstanceAsync(id);
        await probe.WaitForLineAsync("disposing");

        var refused = await Assert.ThrowsAsync<PoolCallException>(() => rig.CreateAsync(request));
        await File.WriteAllTextAsync(releaseDispose, "go");
        await disposing.WaitAsync(HangGuard);
        await rig.Host.WhenCopyEnded(id).WaitAsync(HangGuard);
        var recreated = await rig.CreateAsync(request);

        refused.Code.Should().Be(PluginCallCodes.PreviousCopyRunning);
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task A_create_racing_a_dispose_is_never_answered_instance_exists()
    {
        await using var rig = await PoolRig.StartAsync();
        var codes = new List<string?>();

        for (var round = 0; round < 200; round++)
        {
            var id = Guid.NewGuid();
            var probe = rig.NewProbe();
            var request = rig.CreateRequest(id, probe);
            await rig.CreateAsync(request);
            var disposing = rig.DisposeInstanceAsync(id);
            await probe.WaitForLineAsync("disposed");
            var racing = rig.CreateAsync(request);

            await disposing.WaitAsync(HangGuard);
            try
            {
                await racing.WaitAsync(HangGuard);
                codes.Add(null);
                await rig.DisposeInstanceAsync(id);
            }
            catch (PoolCallException failure)
            {
                codes.Add(failure.Code);
            }
        }

        codes.Should().OnlyContain(code => code == null || code == PluginCallCodes.PreviousCopyRunning);
    }

    [Fact]
    public async Task A_start_that_succeeds_after_its_caller_gave_up_is_stopped_before_it_is_disposed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)));
        using var cancellation = new CancellationTokenSource();
        var start = rig.StartInstanceAsync(id, cancellation.Token);
        await probe.WaitForLineAsync("starting");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        await rig.DisposeInstanceAsync(id);
        await File.WriteAllTextAsync(releaseStart, "go");
        await rig.Host.WhenCopyEnded(id).WaitAsync(HangGuard);

        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "started" or "stopped" or "disposed")
            .Should().Equal("started", "stopped", "disposed");
    }

    [Fact]
    public async Task A_dispose_of_a_started_instance_that_was_not_stopped_stops_it_first()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe));
        await rig.StartInstanceAsync(id);

        await rig.DisposeInstanceAsync(id);

        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "started" or "stopped" or "disposed")
            .Should().Equal("started", "stopped", "disposed");
    }

    [Fact]
    public async Task A_stop_that_began_before_a_late_start_returned_does_not_keep_the_dispose_from_stopping_it()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)));
        var start = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("starting");

        await rig.StopInstanceAsync(id);
        await File.WriteAllTextAsync(releaseStart, "go");
        await start.WaitAsync(HangGuard);
        await rig.DisposeInstanceAsync(id);

        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "started" or "stopped" or "disposed")
            .TakeLast(3).Should().Equal("started", "stopped", "disposed");
    }

    [Fact]
    public async Task Shutdown_while_an_abandoned_start_runs_stops_the_instance_after_the_start_returned()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var releaseStart = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-start");
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("start", "block:" + releaseStart)));
        using var cancellation = new CancellationTokenSource();
        var start = rig.StartInstanceAsync(id, cancellation.Token);
        await probe.WaitForLineAsync("starting");
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        var stopping = rig.Host.StopAllAsync(CancellationToken.None);
        await probe.WaitForLineAsync("stopped");
        await File.WriteAllTextAsync(releaseStart, "go");
        await stopping.WaitAsync(HangGuard);
        await rig.Host.WhenCopyEnded(id).WaitAsync(HangGuard);

        probe.Lines().Select(line => line.Split(' ')[0]).Where(line => line is "started" or "stopped" or "disposed")
            .TakeLast(3).Should().Equal("started", "stopped", "disposed");
    }

    [Fact]
    public async Task Shutdown_stops_a_started_instance_once()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe));
        await rig.StartInstanceAsync(id);
        await rig.Pair.StopAAsync();

        await rig.Host.StopAllAsync(CancellationToken.None).WaitAsync(HangGuard);

        probe.Lines().Count(line => line == "stopped").Should().Be(1);
        probe.Lines().Should().Contain("disposed");
    }

    [Fact]
    public async Task A_health_getter_that_throws_right_after_start_reports_unhealthy_and_the_start_succeeds()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("health", "throw")));

        var report = await rig.StartInstanceAsync(id);

        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Contain(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task A_health_getter_that_throws_a_timeout_itself_is_reported_with_its_own_exception_not_as_a_missed_deadline()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("health", "timeout")));

        var report = await rig.StartInstanceAsync(id);

        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Contain(nameof(TimeoutException)).And.NotContain("did not answer");
    }

    [Fact]
    public async Task A_health_getter_that_hangs_right_after_start_reports_unhealthy_at_the_health_deadline()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("health", "hang")));

        var starting = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("health");
        await rig.HostTime.WhenTimerCreated(PoolDeadlines.Health).WaitAsync(HangGuard);
        rig.HostTime.Advance(PoolDeadlines.Health);
        var report = await starting.WaitAsync(HangGuard);
        await rig.StopInstanceAsync(id);
        await probe.WaitForLineAsync("stopped");

        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        report.Message.Should().Contain("did not answer");
        probe.Lines().Should().Contain("stopped");
    }

    [Fact]
    public async Task A_health_getter_that_hangs_at_start_does_not_keep_the_id_refused()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        var request = rig.CreateRequest(id, probe, ("health", "hang"));
        await rig.CreateAsync(request);
        var starting = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("health");
        await rig.HostTime.WhenTimerCreated(PoolDeadlines.Health).WaitAsync(HangGuard);
        rig.HostTime.Advance(PoolDeadlines.Health);
        var report = await starting.WaitAsync(HangGuard);

        await rig.DisposeInstanceAsync(id).WaitAsync(HangGuard);
        var recreated = await rig.CreateAsync(request).WaitAsync(HangGuard);

        report.Status.Should().Be(PluginHealthStatus.Unhealthy);
        recreated.Capabilities.Input.Should().BeTrue();
    }

    [Fact]
    public async Task A_dispose_that_throws_fails_with_the_plugins_message_as_plugin_failed()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("dispose", "throw")));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.DisposeInstanceAsync(id));

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Be("InvalidOperationException: dispose refused");
    }

    [Fact]
    public async Task A_dispose_that_throws_not_supported_fails_as_plugin_not_supported()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("dispose", "unsupported")));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => rig.DisposeInstanceAsync(id));

        failure.Code.Should().Be(PluginCallCodes.PluginNotSupported);
    }

    public enum InputCall
    {
        Resync,
        Raw,
        Typed,
    }

    public static TheoryData<InputCall> InputCalls => new(InputCall.Resync, InputCall.Raw, InputCall.Typed);

    [Theory]
    [MemberData(nameof(InputCalls))]
    public async Task A_forwarded_call_runs_the_plugin_under_the_mark(InputCall call)
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("holder", "record")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(HangGuard);

        await SendAsync(rig, id, call, forwarded: true);

        probe.Lines().Should().Contain("holder:PluginHolderUnavailableException:AlreadyForwarded");
        rig.Recorded<HolderResyncRequest>().Should().BeEmpty();
        rig.Recorded<HolderRawCommandRequest>().Should().BeEmpty();
        rig.Recorded<HolderTypedCommandRequest>().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(InputCalls))]
    public async Task A_call_that_is_not_forwarded_runs_without_the_mark(InputCall call)
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var probe = rig.NewProbe();
        await rig.CreateAsync(rig.CreateRequest(id, probe, ("holder", "record")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(HangGuard);

        await SendAsync(rig, id, call, forwarded: false);
        await SendAsync(rig, id, call, forwarded: true);
        await SendAsync(rig, id, call, forwarded: false);

        probe.Lines().Where(line => line.StartsWith("holder:", StringComparison.Ordinal)).Should().Equal(
            "holder:ok",
            "holder:PluginHolderUnavailableException:AlreadyForwarded",
            "holder:ok");
        (rig.Recorded<HolderResyncRequest>().Count + rig.Recorded<HolderRawCommandRequest>().Count + rig.Recorded<HolderTypedCommandRequest>().Count).Should().Be(2);
    }

    [Fact]
    public async Task An_argument_exception_and_a_refused_second_hop_cross_with_their_own_codes()
    {
        await using var rig = await PoolRig.StartAsync();
        var invalid = Guid.NewGuid();
        var again = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(invalid, null, ("holder", "rethrow"), ("holder-resource", "")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(HangGuard);
        await rig.CreateAsync(rig.CreateRequest(again, null, ("holder", "rethrow")).With(grant => grant with { Facades = [HostFacades.ConnectionOwnership] })).WaitAsync(HangGuard);

        var argument = await Assert.ThrowsAsync<PoolCallException>(() => rig.ResyncAsync(invalid).WaitAsync(HangGuard));
        var secondHop = await Assert.ThrowsAsync<PoolCallException>(() => rig.ResyncForwardedAsync(again, true).WaitAsync(HangGuard));

        argument.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        secondHop.Code.Should().Be(PluginCallCodes.PluginForwardedAgain);
    }

    private static Task SendAsync(PoolRig rig, Guid id, InputCall call, bool forwarded) =>
        (call switch
        {
            InputCall.Resync => rig.ResyncForwardedAsync(id, forwarded),
            InputCall.Raw => rig.CommandForwardedAsync(id, "dev-1", "echo", "{}", forwarded),
            _ => rig.TypedCommandForwardedAsync(id, "dev-1", DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true)), forwarded),
        }).WaitAsync(HangGuard);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string> FailedCreateCodeAsync(PoolRig rig)
    {
        var request = rig.CreateRequest(Guid.NewGuid()).With(grant => grant with { PluginTypeId = "pool-fixture-json" });
        try
        {
            await rig.CreateAsync(request);
            return "created";
        }
        catch (PoolCallException refusal)
        {
            return refusal.Code;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CreateStartAndDisposeAsync(PoolRig rig, params (string Key, string Value)[] config)
    {
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, config));
        await rig.StartInstanceAsync(id);
        await rig.StopInstanceAsync(id);
        await rig.DisposeInstanceAsync(id);
    }
}
