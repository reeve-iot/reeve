using Reeve.Infrastructure.Tests.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane;
using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorPictureProbeTests
{
    private static readonly TimeSpan StepBudget = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task A_plugin_that_is_not_running_gives_no_verdict_inside_the_warmup_and_failing_after_it()
    {
        var rig = new Rig();
        rig.Plugins.GetPlugin(rig.Instance).Returns((IReevePlugin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: true, CancellationToken.None)).Should().BeNull();
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_plugin_that_is_absent_while_the_table_of_remote_instances_is_not_known_gives_no_verdict_and_not_failing()
    {
        var rig = new Rig();
        rig.Plugins.GetPlugin(rig.Instance).Returns((IReevePlugin?)null);
        rig.Plugins.RemoteTableUnknown.Returns(true);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_plugin_that_is_not_running_in_safe_mode_gives_no_verdict_at_any_time()
    {
        var rig = new Rig();
        rig.Plugins.GetPlugin(rig.Instance).Returns((IReevePlugin?)null);
        rig.SafeMode.IsActive.Returns(true);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().BeNull();
        await rig.Origins.DidNotReceiveWithAnyArgs().ResolveAsync(default, default!, default);
    }

    private static string OriginAnswer(string baseUri) =>
        "{\"origin\":{\"baseUri\":\"" + baseUri + "\",\"snapshotPath\":\"/snapshot.jpg\",\"mseStreamPath\":null,\"headers\":{},\"eventSnapshotPathTemplate\":null,\"eventClipPathTemplate\":null}}";

    [Fact]
    public async Task A_camera_whose_media_origin_is_read_through_a_forward_is_probed_like_a_local_one()
    {
        var camera = new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemotePluginRig(Reeve.PluginHost.Protocol.Plugins.InstanceContracts.CameraMedia);
        camera.Forward.PoolAnswers(OriginAnswer("http://192.0.2.9:1984/"));
        var rig = new Rig(camera.Plugin);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        rig.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[3]) });

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
    }

    [Fact]
    public async Task A_remote_camera_with_no_origin_for_the_source_and_no_negotiation_is_a_camera_with_nothing_to_check_as_a_local_one_is()
    {
        var camera = new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemotePluginRig(Reeve.PluginHost.Protocol.Plugins.InstanceContracts.CameraMedia);
        camera.Forward.PoolAnswers("{\"origin\":null}");
        var rig = new Rig(camera.Plugin);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
    }

    [Fact]
    public async Task A_remote_camera_whose_read_the_host_never_ran_is_not_a_pass_and_answers_as_a_plugin_that_is_not_running_here()
    {
        var camera = new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemotePluginRig(Reeve.PluginHost.Protocol.Plugins.InstanceContracts.CameraMedia);
        camera.Forward.SenderRouter.AskOwnerAsync(default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult<Reeve.Application.Abstractions.OwnerAnswer>(new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NotTaken)));
        var rig = new Rig(camera.Plugin);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: true, CancellationToken.None)).Should().BeNull();
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
        rig.SafeMode.IsActive.Returns(true);
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().BeNull();
        await rig.Opener.DidNotReceiveWithAnyArgs().CanNegotiateAsync(default, default!, default);
    }

    [Fact]
    public async Task A_remote_camera_whose_origin_only_the_host_can_reach_is_not_a_pass_and_answers_as_a_plugin_that_is_not_running_here()
    {
        var camera = new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemotePluginRig(Reeve.PluginHost.Protocol.Plugins.InstanceContracts.CameraMedia);
        camera.Forward.PoolAnswers(OriginAnswer("http://127.0.0.1:1984/"));
        var rig = new Rig(camera.Plugin);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: true, CancellationToken.None)).Should().BeNull();
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Theory]
    [InlineData("forward-failed")]
    [InlineData("unconfirmed")]
    [InlineData("plugin-failure")]
    public async Task A_remote_camera_whose_origin_read_failed_for_any_reason_is_not_a_pass_and_answers_as_a_plugin_that_is_not_running_here(string failure)
    {
        var camera = new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemotePluginRig(Reeve.PluginHost.Protocol.Plugins.InstanceContracts.CameraMedia);
        if (failure == "plugin-failure")
        {
            camera.Forward.PoolFails(new Reeve.PluginHost.Protocol.Session.PoolCallException("plugin_failed", "the camera did not answer"));
        }
        else
        {
            camera.Forward.SenderRouter.AskOwnerAsync(default!, default!, default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult<Reeve.Application.Abstractions.OwnerAnswer>(failure == "unconfirmed"
                    ? new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer)
                    : new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.Fault)));
        }

        var rig = new Rig(camera.Plugin);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: true, CancellationToken.None)).Should().BeNull();
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
        await rig.Opener.DidNotReceiveWithAnyArgs().CanNegotiateAsync(default, default!, default);
    }

    [Fact]
    public async Task A_local_camera_whose_origin_read_fails_is_no_longer_a_pass_and_answers_as_a_plugin_that_is_not_running_here()
    {
        var rig = new Rig(new FailingMediaPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);

        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: true, CancellationToken.None)).Should().BeNull();
        (await rig.Probe().ProbeAsync(rig.Route, withinWarmup: false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 3, BabyMonitorVerdict.Ok)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3, BabyMonitorVerdict.Failing)]
    [InlineData(HttpStatusCode.OK, 0, BabyMonitorVerdict.Failing)]
    public async Task A_snapshot_is_judged_by_its_status_and_by_having_a_body(HttpStatusCode status, int bytes, BabyMonitorVerdict expected)
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        rig.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(new byte[bytes]) });

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(expected);
    }

    [Fact]
    public async Task A_snapshot_whose_transport_throws_is_failing()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        rig.Handler = (_, _) => throw new HttpRequestException("refused");

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_snapshot_whose_headers_are_withheld_is_failing_once_the_snapshot_timeout_has_passed_and_not_before()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(HttpStatusCode.OK); };

        var probe = rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget - TimeSpan.FromMilliseconds(1));
        probe.IsCompleted.Should().BeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_snapshot_body_that_stalls_after_the_headers_is_failing_within_the_same_budget()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(entered)) });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget);

        (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_plane_source_that_starts_after_the_remux_first_gives_up_is_not_reported_as_no_picture()
    {
        var rig = new Rig { Plane = Rig.ConfiguredPlane() };
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.PlaneSnapshotOrigin());
        var calls = 0;
        rig.Handler = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) < 3
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[3]) });

        var verdict = await rig.RunAsync(rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None));

        verdict.Should().Be(BabyMonitorVerdict.Ok);
        rig.Time.GetUtcNow().Should().BeBefore(rig.Started + rig.Plane.PlaneReadTimeout);
    }

    [Fact]
    public async Task A_plane_source_that_never_starts_is_failing_only_once_the_plane_has_stopped_waiting_for_it()
    {
        var rig = new Rig { Plane = Rig.ConfiguredPlane() };
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.PlaneSnapshotOrigin());
        var calls = 0;
        rig.Handler = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)); };

        var verdict = await rig.RunAsync(rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None));

        verdict.Should().Be(BabyMonitorVerdict.Failing);
        rig.Time.GetUtcNow().Should().BeOnOrAfter(rig.Started + rig.Plane.PlaneReadTimeout);
        calls.Should().BeGreaterThan(1).And.BeLessThanOrEqualTo(4);
    }

    [Fact]
    public async Task A_snapshot_from_outside_the_plane_is_asked_once()
    {
        var rig = new Rig { Plane = Rig.ConfiguredPlane() };
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        var calls = 0;
        rig.Handler = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)); };

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_snapshot_path_outside_the_origin_is_failing()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaOrigin(new Uri("http://wl:1984/"), "//other.example/frame.jpg", null));

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_resolver_that_throws_is_failing()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns<Task<CameraMediaOrigin?>>(_ => throw new InvalidOperationException("boom"));

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_resolver_that_never_completes_and_ignores_its_token_is_failing_within_five_seconds()
    {
        var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return new TaskCompletionSource<CameraMediaOrigin?>().Task; });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget - TimeSpan.FromMilliseconds(1));
        probe.IsCompleted.Should().BeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_resolver_that_blocks_its_thread_is_failing_once_its_budget_has_passed()
    {
        var rig = new Rig();
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.Set(); release.Wait(); return Task.FromResult<CameraMediaOrigin?>(null); });

        try
        {
            var probe = Task.Run(() => rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None));
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            rig.Time.Advance(StepBudget);

            (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_negotiation_check_that_blocks_its_thread_gives_no_verdict_once_its_budget_has_passed()
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.Set(); release.Wait(); return Task.FromResult(true); });

        try
        {
            var probe = Task.Run(() => rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None));
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            rig.Time.Advance(StepBudget);

            (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_snapshot_transport_that_blocks_its_thread_is_failing_once_the_snapshot_timeout_has_passed()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        rig.Handler = (_, _) => { entered.Set(); release.Wait(TestContext.Current.CancellationToken); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); };

        try
        {
            var probe = Task.Run(() => rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None));
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            rig.Time.Advance(StepBudget);

            (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_scope_whose_disposal_waits_does_not_hold_the_probe_past_the_budget_and_is_disposed_when_the_abandoned_call_ends()
    {
        var rig = new Rig();
        var disposal = new GatedDisposal();
        rig.Configure = services =>
        {
            services.AddSingleton(disposal);
            services.AddScoped<ICameraMediaOriginResolver>(provider => { provider.GetRequiredService<ScopedHolder>(); return rig.Origins; });
            services.AddScoped<ScopedHolder>();
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new TaskCompletionSource<CameraMediaOrigin?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return ends.Task; });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget);

        (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
        ends.SetResult(null);
        disposal.Release();
        await disposal.Disposed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_resolver_that_never_returns_is_called_once_however_many_rounds_pass_and_every_round_is_failing_until_it_ends()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var calls = 0;
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); return Task.FromResult<CameraMediaOrigin?>(null); });

        try
        {
            var first = probe.ProbeAsync(rig.Route, false, CancellationToken.None);
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            rig.Time.Advance(StepBudget);
            (await first.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
            for (var round = 0; round < 10; round++)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(30));
                (await probe.ProbeAsync(rig.Route, false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
            }
            calls.Should().Be(1);
        }
        finally { release.Set(); }

        (await Eventually(async () => await probe.ProbeAsync(rig.Route, false, CancellationToken.None) == BabyMonitorVerdict.Ok)).Should().BeTrue("the call that ended frees its slot");
        calls.Should().Be(2);
    }

    [Fact]
    public async Task A_negotiation_check_that_never_returns_is_called_once_and_every_round_gives_no_verdict_until_it_ends()
    {
        var rig = new Rig(new WebRtcPlugin());
        var probe = rig.Probe();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { Interlocked.Increment(ref calls); entered.TrySetResult(); return ends.Task; });

        var first = probe.ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget);
        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
        for (var round = 0; round < 5; round++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(30));
            (await probe.ProbeAsync(rig.Route, false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
        }
        calls.Should().Be(1);

        ends.SetResult(true);
        (await Eventually(async () => await probe.ProbeAsync(rig.Route, false, CancellationToken.None) == BabyMonitorVerdict.Ok)).Should().BeTrue();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task A_snapshot_transport_that_never_returns_is_opened_once_and_every_round_is_failing_until_it_ends()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        var opens = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler = (_, _) =>
        {
            if (Interlocked.Increment(ref opens) > 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
            entered.TrySetResult();
            return ends.Task;
        };

        var first = probe.ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget);
        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
        for (var round = 0; round < 5; round++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(30));
            (await probe.ProbeAsync(rig.Route, false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
        }
        opens.Should().Be(1);

        ends.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
        (await Eventually(async () => await probe.ProbeAsync(rig.Route, false, CancellationToken.None) == BabyMonitorVerdict.Ok)).Should().BeTrue();
        opens.Should().Be(2);
    }

    [Fact]
    public async Task A_call_that_ended_in_time_does_not_hold_its_slot_and_a_hung_one_of_another_camera_does_not_hold_this_one()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        var calls = 0;
        var other = new BabyMonitorCameraRoute(rig.Instance, "cam-2");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(_ => { Interlocked.Increment(ref calls); return Task.FromResult<CameraMediaOrigin?>(null); });
        rig.Origins.ResolveAsync(rig.Instance, other.ExternalId, Arg.Any<CancellationToken>()).Returns(_ => { entered.TrySetResult(); return new TaskCompletionSource<CameraMediaOrigin?>().Task; });

        var hung = probe.ProbeAsync(other, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await probe.ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
        (await probe.ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
        calls.Should().Be(2);

        rig.Time.Advance(StepBudget);
        (await hung.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_call_abandoned_by_a_stop_keeps_its_slot_until_it_ends_and_then_frees_it()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new TaskCompletionSource<CameraMediaOrigin?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(_ => { Interlocked.Increment(ref calls); entered.TrySetResult(); return ends.Task; });

        var stopped = probe.ProbeAsync(rig.Route, false, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await stopped.Invoking(p => p.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();

        (await probe.ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
        calls.Should().Be(1);
        ends.SetResult(null);
        (await Eventually(async () => await probe.ProbeAsync(rig.Route, false, CancellationToken.None) == BabyMonitorVerdict.Ok)).Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_the_callers_token_during_a_negotiation_check_surfaces_the_cancellation()
    {
        var rig = new Rig(new WebRtcPlugin());
        using var stop = new CancellationTokenSource();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return new TaskCompletionSource<bool>().Task; });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();

        await probe.Invoking(p => p.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Across_rounds_a_camera_whose_plugin_call_hangs_is_called_once_and_reads_failing_each_round_while_the_other_camera_is_probed_normally()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        var camera = Guid.NewGuid(); var otherCamera = Guid.NewGuid();
        var hungRoute = rig.Route; var goodRoute = new BabyMonitorCameraRoute(rig.Instance, "cam-2");
        var board = new BabyMonitorPictureBoard(rig.Time);
        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [camera] = hungRoute, [otherCamera] = goodRoute }, []);
        var otherDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new BabyMonitorPictureProbeLoop(board, new SignallingProbe(probe, goodRoute, otherDone), Options.Create(new BabyMonitorOptions()), rig.Time, NullLogger<BabyMonitorPictureProbeLoop>.Instance);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var calls = 0;
        rig.Origins.ResolveAsync(rig.Instance, hungRoute.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); return Task.FromResult<CameraMediaOrigin?>(null); });
        rig.Origins.ResolveAsync(rig.Instance, goodRoute.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        var run = loop.BeginRun();
        var expected = new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Failing, [otherCamera] = BabyMonitorVerdict.Ok };

        try
        {
            loop.Round(run, CancellationToken.None);
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            await otherDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
            rig.Time.Advance(StepBudget);
            await run.Settled().WaitAsync(TimeSpan.FromSeconds(5));
            board.TakeNew().Should().Equal(expected);
            for (var round = 0; round < 10; round++)
            {
                rig.Time.Advance(TimeSpan.FromSeconds(30));
                loop.Round(run, CancellationToken.None);
                await run.Settled().WaitAsync(TimeSpan.FromSeconds(5));
                board.TakeNew().Should().Equal(expected);
            }
            calls.Should().Be(1);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_camera_that_leaves_the_targets_while_its_call_hangs_is_not_waited_for_and_is_called_again_once_the_call_ends()
    {
        var rig = new Rig();
        var probe = rig.Probe();
        var camera = Guid.NewGuid();
        var board = new BabyMonitorPictureBoard(rig.Time);
        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [camera] = rig.Route }, []);
        var loop = new BabyMonitorPictureProbeLoop(board, probe, Options.Create(new BabyMonitorOptions()), rig.Time, NullLogger<BabyMonitorPictureProbeLoop>.Instance);
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ends = new TaskCompletionSource<CameraMediaOrigin?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(_ => { Interlocked.Increment(ref calls); entered.TrySetResult(); return ends.Task; });
        var run = loop.BeginRun();

        loop.Round(run, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?>(), []);
        loop.Round(run, CancellationToken.None);
        rig.Time.Advance(StepBudget);
        await run.Settled().WaitAsync(TimeSpan.FromSeconds(5));
        board.TakeNew().Should().BeEmpty();

        board.SetTargets(new Dictionary<Guid, BabyMonitorCameraRoute?> { [camera] = rig.Route }, []);
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        loop.Round(run, CancellationToken.None);
        await run.Settled().WaitAsync(TimeSpan.FromSeconds(5));
        board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Failing });
        calls.Should().Be(1);

        ends.SetResult(null);
        (await Eventually(async () => await probe.ProbeAsync(rig.Route, false, CancellationToken.None) == BabyMonitorVerdict.Ok))
            .Should().BeTrue("the slot freed when the abandoned call ended");
        calls.Should().Be(2);

        rig.Time.Advance(TimeSpan.FromSeconds(30));
        loop.Round(run, CancellationToken.None);
        await run.Settled().WaitAsync(TimeSpan.FromSeconds(5));
        board.TakeNew().Should().Equal(new Dictionary<Guid, BabyMonitorVerdict> { [camera] = BabyMonitorVerdict.Ok });
        calls.Should().Be(3);
    }

    private static async Task<bool> Eventually(Func<Task<bool>> check)
    {
        try { await Spin.UntilAsync(check, TimeSpan.FromSeconds(20)); return true; }
        catch (TimeoutException) { return false; }
    }

    [Theory]
    [InlineData(true, BabyMonitorVerdict.Ok)]
    [InlineData(false, null)]
    public async Task Without_a_snapshot_a_webrtc_plugin_is_judged_by_its_negotiation(bool negotiates, BabyMonitorVerdict? expected)
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(negotiates);

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(expected);
    }

    [Fact]
    public async Task Without_a_snapshot_a_webrtc_plugin_whose_negotiation_check_throws_gives_no_verdict()
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns<Task<bool>>(_ => throw new InvalidOperationException("boom"));

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Without_a_snapshot_a_webrtc_plugin_whose_negotiation_check_hangs_gives_no_verdict_after_five_seconds()
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return new TaskCompletionSource<bool>().Task; });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Time.Advance(StepBudget - TimeSpan.FromMilliseconds(1));
        probe.IsCompleted.Should().BeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        (await probe.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
    }

    [Fact]
    public async Task A_camera_with_neither_snapshot_nor_webrtc_source_is_assumed_to_have_a_picture()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(false);

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
    }

    [Fact]
    public async Task With_a_snapshot_the_negotiation_check_is_never_asked()
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        rig.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Ok);
        await rig.Opener.DidNotReceiveWithAnyArgs().CanNegotiateAsync(default, default!, default);
    }

    [Fact]
    public async Task Cancelling_the_callers_token_surfaces_the_cancellation_and_not_a_verdict()
    {
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>())
            .Returns(call => { entered.TrySetResult(); return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith<CameraMediaOrigin?>(_ => null, TaskContinuationOptions.OnlyOnRanToCompletion); });

        var probe = rig.Probe().ProbeAsync(rig.Route, false, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();

        await probe.Invoking(p => p.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancelling_the_callers_token_during_a_snapshot_read_surfaces_the_cancellation()
    {
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Handler = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return new HttpResponseMessage(HttpStatusCode.OK); };

        var probe = rig.Probe().ProbeAsync(rig.Route, false, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();

        await probe.Invoking(p => p.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_resolver_that_cancels_itself_while_the_caller_is_not_stopping_is_failing()
    {
        var rig = new Rig();
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns<Task<CameraMediaOrigin?>>(_ => throw new OperationCanceledException("plugin timeout"));

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_snapshot_cut_by_the_proxys_own_deadline_is_failing_whether_in_the_headers_or_the_body()
    {
        var headers = new Rig();
        headers.Origins.ResolveAsync(headers.Instance, headers.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        headers.Handler = (_, _) => throw new TaskCanceledException("deadline");
        (await headers.Probe().ProbeAsync(headers.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);

        var body = new Rig();
        body.Origins.ResolveAsync(body.Instance, body.Route.ExternalId, Arg.Any<CancellationToken>()).Returns(Rig.SnapshotOrigin());
        body.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CancellingStream()) });
        (await body.Probe().ProbeAsync(body.Route, false, CancellationToken.None)).Should().Be(BabyMonitorVerdict.Failing);
    }

    [Fact]
    public async Task A_negotiation_check_that_cancels_itself_while_the_caller_is_not_stopping_gives_no_verdict()
    {
        var rig = new Rig(new WebRtcPlugin());
        rig.Origins.ResolveAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns((CameraMediaOrigin?)null);
        rig.Opener.CanNegotiateAsync(rig.Instance, rig.Route.ExternalId, Arg.Any<CancellationToken>()).Returns<Task<bool>>(_ => throw new OperationCanceledException("plugin timeout"));

        (await rig.Probe().ProbeAsync(rig.Route, false, CancellationToken.None)).Should().BeNull();
    }

    private sealed class SignallingProbe(IBabyMonitorPictureProbe inner, BabyMonitorCameraRoute watched, TaskCompletionSource done) : IBabyMonitorPictureProbe
    {
        public async Task<BabyMonitorVerdict?> ProbeAsync(BabyMonitorCameraRoute route, bool withinWarmup, CancellationToken ct)
        {
            try { return await inner.ProbeAsync(route, withinWarmup, ct); }
            finally { if (route == watched) done.TrySetResult(); }
        }
    }

    private sealed class GatedDisposal
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Disposed => disposed.Task;
        public void Release() => gate.TrySetResult();
        public async ValueTask WaitAsync() { await gate.Task; disposed.TrySetResult(); }
    }

    private sealed class ScopedHolder(GatedDisposal disposal) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => disposal.WaitAsync();
    }

    private class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FailingMediaPlugin : PlainPlugin, ICameraMediaSource
    {
        public ValueTask<CameraMediaOrigin?> GetMediaOriginAsync(string deviceSourceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the camera did not answer");
    }

    private sealed class WebRtcPlugin : PlainPlugin, ICameraWebRtcSource
    {
        public ValueTask<CameraWebRtcOpening> OpenWebRtcSessionAsync(string deviceSourceId, CameraWebRtcSessionOptions options, ICameraSignalSink sink, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(CameraWebRtcOpening.NotSupported);
    }

    private sealed class StallingStream(TaskCompletionSource entered) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class CancellingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new OperationCanceledException("deadline");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new OperationCanceledException("deadline");
    }

    private sealed class StubHandler(Rig rig) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            rig.NoteAttempt();
            return rig.Handler(request, cancellationToken);
        }
    }

    private sealed class TrackedTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly Lock gate = new();
        private readonly List<TrackedTimer> armed = [];
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public DateTimeOffset? NextDue
        {
            get { lock (gate) return armed.Select(timer => timer.Due).Where(due => due is not null).Min(); }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TrackedTimer(this, dueTime, period);
            timer.Inner = base.CreateTimer(
                timerState =>
                {
                    timer.Fired();
                    callback(timerState);
                },
                state, dueTime, period);
            lock (gate) armed.Add(timer);
            Interlocked.Increment(ref _created);
            return timer;
        }

        private void Forget(TrackedTimer timer) { lock (gate) armed.Remove(timer); }

        private sealed class TrackedTimer : ITimer
        {
            private readonly TrackedTime owner;
            private TimeSpan period;

            public TrackedTimer(TrackedTime owner, TimeSpan dueTime, TimeSpan period)
            {
                this.owner = owner;
                this.period = period;
                Due = DueAt(dueTime);
            }

            public ITimer Inner { get; set; } = null!;

            public DateTimeOffset? Due { get; private set; }

            private DateTimeOffset? DueAt(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;

            public void Fired()
            {
                if (period > TimeSpan.Zero) Due = owner.GetUtcNow() + period;
                else owner.Forget(this);
            }

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
            {
                period = newPeriod;
                Due = DueAt(dueTime);
                return Inner.Change(dueTime, newPeriod);
            }

            public void Dispose()
            {
                owner.Forget(this);
                Inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                owner.Forget(this);
                return Inner.DisposeAsync();
            }
        }
    }

    private sealed class Rig
    {
        public readonly TrackedTime Time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        public readonly IPluginInstanceManager Plugins = Substitute.For<IPluginInstanceManager>();
        public readonly ISafeModeState SafeMode = Substitute.For<ISafeModeState>();
        public readonly ICameraMediaOriginResolver Origins = Substitute.For<ICameraMediaOriginResolver>();
        public readonly ICameraWebRtcSessionOpener Opener = Substitute.For<ICameraWebRtcSessionOpener>();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        public readonly Guid Instance = Guid.NewGuid();
        public Action<IServiceCollection>? Configure;
        public MediaPlaneSettings Plane = new();
        public readonly DateTimeOffset Started;
        public BabyMonitorCameraRoute Route => new(Instance, "cam-1");
        private int attempts;
        private int createdAtAttempt;

        public void NoteAttempt()
        {
            Volatile.Write(ref createdAtAttempt, Time.Created);
            Interlocked.Increment(ref attempts);
        }

        public Rig(IReevePlugin? plugin = null)
        {
            Started = Time.GetUtcNow();
            Plugins.GetPlugin(Instance).Returns(plugin ?? new PlainPlugin());
        }

        public async Task<BabyMonitorVerdict?> RunAsync(Task<BabyMonitorVerdict?> probe)
        {
            var accounted = 0;
            while (true)
            {
                await Spin.UntilAsync(() => probe.IsCompleted
                    || (Volatile.Read(ref attempts) > 0 && Time.Created > Math.Max(Volatile.Read(ref createdAtAttempt), accounted)));
                if (probe.IsCompleted) break;
                accounted = Time.Created;
                Time.Advance(Time.NextDue!.Value - Time.GetUtcNow());
            }

            return await probe.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public static readonly Uri RemuxAddress = new("http://remux:1984/");

        public static MediaPlaneSettings ConfiguredPlane() => new()
        {
            ControlAddress = new Uri("http://plane:9997/"),
            SignallingAddress = new Uri("http://plane:8889/"),
            Username = "reeve",
            RemuxAddress = RemuxAddress,
            RtspAddress = new Uri("rtsp://127.0.0.1:8554/"),
        };

        public static CameraMediaOrigin PlaneSnapshotOrigin() => new(RemuxAddress, "/api/frame.jpeg?src=cam", null);

        public static CameraMediaOrigin SnapshotOrigin() => new(new Uri("http://wl:1984/"), "/api/frame.jpeg?src=cam", null);

        public BabyMonitorPictureProbe Probe()
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => Origins);
            services.AddScoped(_ => Opener);
            services.AddSingleton(new CameraProxyClient(new HttpClient(new StubHandler(this)), NullLogger<CameraProxyClient>.Instance));
            Configure?.Invoke(services);
            var provider = services.BuildServiceProvider();
            return new(provider.GetRequiredService<IServiceScopeFactory>(), Plugins, SafeMode, Options.Create(new CameraMediaOptions()), FixedMediaPlaneSettings.Of(Plane), Time,
                NullLogger<BabyMonitorPictureProbe>.Instance);
        }
    }
}
