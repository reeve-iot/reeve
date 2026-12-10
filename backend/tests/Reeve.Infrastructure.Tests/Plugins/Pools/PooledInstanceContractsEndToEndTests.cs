using System.Diagnostics;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledInstanceContractsEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string Passcode = "20202021-passcode-marker";
    protected static readonly TimeSpan Guard = PoolHostContainer.Guard;
    protected static readonly WorkloadInstanceRef Workload = new(Guid.Parse("0f3c8a54-7d21-4b6e-9a10-5c2e8d7b4f63"), "wl-1");
    private static readonly Guid Actor = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");
    protected static readonly OnboardingResult Result = new(new NetworkLocation("192.0.2.10", 5540), Passcode, new DeviceDescriptor(4660, 22, 257));

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(Guard);
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task The_menu_lists_views_navigation_and_actions_and_a_read_returns_the_copy_before_the_refresh()
    {
        var plugin = await StartAsync();
        var views = plugin.TryGetCapability<IPluginViewProvider>()!;
        var navigation = plugin.TryGetCapability<IPluginNavigationProvider>()!;

        var startMenuLabel = plugin.Menu.Current.Views!.Single().Label;

        var first = views.Views.Single();
        await plugin.Menu.Settled.WaitAsync(Guard);
        var second = views.Views.Single();
        await plugin.Menu.Settled.WaitAsync(Guard);

        first.ViewId.Should().Be("status");
        first.Label.Should().Be(startMenuLabel);
        navigation.NavigationEntries.Single().ViewId.Should().Be("status");
        plugin.Menu.Current.Actions!.Single().ActionId.Should().Be("pair");
        plugin.Menu.Current.Actions!.Single().RequiredClientCapability.Should().Be("camera");
        ReadCount(second.Label).Should().BeGreaterThan(ReadCount(first.Label));
    }

    [Fact]
    public async Task The_menu_of_a_restarted_instance_is_the_new_copy_s()
    {
        var first = await StartAsync();
        _ = first.Menu.Read();
        await first.Menu.Settled.WaitAsync(Guard);
        var firstMenu = first.Menu.Current;
        firstMenu.Views.Should().NotBeNull();

        SetConfig(("probe", NewProbe().Path), ("views-mode", "throw"));
        RequireOk(await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        var second = (PooledPlugin)manager.GetPlugin(_instanceId)!;

        second.Should().NotBeSameAs(first);
        second.Menu.Current.Views.Should().BeNull();
        second.Menu.Current.Failures.Should().ContainSingle().Which.ExceptionType.Should().Be(nameof(InvalidOperationException));
        first.Menu.Current.Should().BeSameAs(firstMenu);
        second.TryGetCapability<IPluginViewProvider>()!.Views.Should().BeEmpty();
    }

    [Fact]
    public async Task A_view_is_built_in_the_pool_and_may_opt_out_and_a_plugin_failure_surfaces_as_the_plugin_s()
    {
        var views = (await StartAsync()).TryGetCapability<IPluginViewProvider>()!;

        var content = await views.BuildViewAsync("status", CancellationToken.None).WaitAsync(Guard);
        var none = await views.BuildViewAsync("none", CancellationToken.None).WaitAsync(Guard);
        var failing = () => views.BuildViewAsync("throw", CancellationToken.None);

        content.Should().Be(new PluginViewContent("Markdown", "status"));
        none.Should().BeNull();
        (await failing.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(Guard)).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task Diagnostics_are_collected_in_the_pool_and_a_nested_secret_is_redacted_as_in_process()
    {
        var diagnostics = (await StartAsync(("diagnostics", "nested"))).TryGetCapability<IPluginDiagnostics>()!;

        var values = await diagnostics.CollectAsync(CancellationToken.None).WaitAsync(Guard);
        var redacted = PluginDiagnosticsService.RedactCustomData(values);

        values["fixture"].Should().Be(true);
        var outer = (IReadOnlyDictionary<string, object?>)redacted["outer"]!;
        outer["apiKey"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        var item = (IReadOnlyDictionary<string, object?>)((IEnumerable<object?>)outer["items"]!).Single()!;
        item["password"].Should().Be(PluginDiagnosticsService.RedactionPlaceholder);
        item["name"].Should().Be("kept");
    }

    [Fact]
    public async Task A_diagnostics_answer_over_the_frame_is_refused_and_a_value_json_cannot_write_names_its_key()
    {
        var huge = (await StartAsync(("diagnostics", "huge"))).TryGetCapability<IPluginDiagnostics>()!;
        var hugeCollect = () => huge.CollectAsync(CancellationToken.None);
        (await hugeCollect.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(Guard)).Which.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
        await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard);

        SetConfig(("probe", NewProbe().Path), ("diagnostics", "unwritable"));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        var unwritable = ((PooledPlugin)manager.GetPlugin(_instanceId)!).TryGetCapability<IPluginDiagnostics>()!;
        var unwritableCollect = () => unwritable.CollectAsync(CancellationToken.None);

        var failure = (await unwritableCollect.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(Guard)).Which;
        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("'broken'");
    }

    [Fact]
    public async Task The_diagnostics_view_is_built_in_the_pool_and_may_opt_out()
    {
        var shown = await StartAsync();
        var view = await shown.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).WaitAsync(Guard);
        await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard);

        SetConfig(("probe", NewProbe().Path), ("diagnostics-view", "none"));
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        var hidden = ((PooledPlugin)manager.GetPlugin(_instanceId)!).TryGetCapability<IPluginDiagnosticsView>()!;
        var none = await hidden.BuildViewAsync(CancellationToken.None).WaitAsync(Guard);

        view.Should().Be(new DiagnosticsViewDescriptor("Markdown", "fixture"));
        none.Should().BeNull();
    }

    [Fact]
    public async Task A_source_removal_is_described_and_delivered_in_the_pool()
    {
        var probe = NewProbe();
        var plugin = await StartAsync(probe);
        var handler = plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!;

        var text = await ((IAsyncSourceRemovalDescriber)handler).DescribeAsync("src-1", CancellationToken.None).WaitAsync(Guard);
        await handler.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(["a", "b"], ["c"], Actor), CancellationToken.None).WaitAsync(Guard);

        text.Should().Be("Removes src-1");
        handler.DescribeSourceRemoval("src-1").Should().BeNull();
        await ExpectLineAsync(probe, $"removed:a,b|c|{Actor}");
    }

    [Fact]
    public async Task A_discovery_returns_candidates_with_plain_metadata_and_the_provider_type_comes_from_the_facts()
    {
        var discovery = (await StartAsync(("discovery", "candidates"))).TryGetCapability<IDiscoveryProvider>()!;

        var found = await discovery.DiscoverAsync(CancellationToken.None).WaitAsync(Guard);

        discovery.ProviderType.Should().Be("fixture-mdns");
        found.Select(candidate => (candidate.Type, candidate.Identifier, candidate.SuggestedPluginTypeId))
            .Should().Equal(("mdns", "dev-1", "pool-fixture"), ("ssdp", "dev-2", null));
        found[0].Metadata["host"].Should().Be("192.0.2.7");
        found[0].Metadata["port"].Should().Be(8080L);
        found[0].Metadata["secure"].Should().Be(true);
        found[1].Metadata.Should().BeEmpty();
    }

    [Fact]
    public async Task An_onboarding_reads_its_context_and_commissions_with_the_result_and_the_context_that_went_out()
    {
        var onboarding = (await StartAsync(("onboarding", "thread"), ("commission", "echo"))).TryGetCapability<IDeviceOnboardingProvider>()!;

        var context = await onboarding.GetContextAsync(CancellationToken.None).WaitAsync(Guard);
        var commissioned = await onboarding.CompleteOnboardingAsync(Result, context, CancellationToken.None).WaitAsync(Guard);

        onboarding.OnboardingKind.Should().Be("fixture-kind");
        onboarding.DisplayName.Should().Be("Fixture onboarding");
        context.Thread.Should().Be(new ThreadOperationalDataset("0e080000000000010000", "border-agent-1"));
        commissioned.Should().Be(new CommissionResult("192.0.2.10:5540/4660-22-257", $"{Passcode}|0e080000000000010000|border-agent-1", CommissionStatus.Commissioned));
    }

    [Fact]
    public async Task A_commission_that_fails_in_the_plugin_throws_a_failure_without_the_passcode()
    {
        var onboarding = (await StartAsync(("commission", "throw"))).TryGetCapability<IDeviceOnboardingProvider>()!;

        var commission = () => onboarding.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None);

        var failure = (await commission.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(Guard)).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().NotContain(Passcode);
    }

    [Fact]
    public async Task An_http_request_goes_through_the_pool_and_its_answer_comes_back_whole_and_an_oversized_body_is_answered_413()
    {
        var endpoint = (await StartAsync(("http", "echo"))).TryGetCapability<IHttpEndpointPlugin>()!;
        var request = new HttpEndpointRequest("POST", "/hook", "a=1", new Dictionary<string, string> { ["x-one"] = "1", ["accept"] = "text/plain" }, "payload");
        var oversized = new HttpEndpointRequest("POST", "/hook", null, new Dictionary<string, string>(), new string('x', PoolPayloadLimits.MaxEndpointBodyBytes + 1));

        var answer = await endpoint.HandleRequestAsync(request, CancellationToken.None).WaitAsync(Guard);
        var refused = await endpoint.HandleRequestAsync(oversized, CancellationToken.None).WaitAsync(Guard);

        answer.Status.Should().Be(201);
        answer.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["content-type"] = "text/plain", ["x-method"] = "POST" });
        answer.Body.Should().Be("POST|/hook|a=1|accept=text/plain,x-one=1|payload");
        refused.Status.Should().Be(413);
    }

    private static int ReadCount(string label) => int.Parse(label["Status ".Length..], System.Globalization.CultureInfo.InvariantCulture);

    private static async Task ExpectLineAsync(ProbeFile probe, string line)
    {
        try
        {
            await probe.WaitForLineAsync(line);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The probe never showed '{line}'. It shows: {string.Join(" | ", probe.Lines())}");
        }
    }

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected Task<PooledPlugin> StartAsync(params (string Key, string Value)[] config) => StartAsync(NewProbe(), config);

    private protected async Task<PooledPlugin> StartAsync(ProbeFile probe, params (string Key, string Value)[] config)
    {
        await container.ReplicaAsync();
        SetConfig([("probe", probe.Path), .. config]);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        return (PooledPlugin)manager.GetPlugin(_instanceId)!;
    }
}

public sealed class PooledInstanceContractsEndToEndTestsOverPipes() : PooledInstanceContractsEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task After_the_pool_is_killed_every_proxy_fails_session_ended_without_waiting_and_works_again_after_the_relaunch()
    {
        var config = new (string Key, string Value)[] { ("discovery", "candidates"), ("onboarding", "thread"), ("commission", "echo"), ("http", "echo") };
        var plugin = await StartAsync(config);
        var views = plugin.TryGetCapability<IPluginViewProvider>()!;
        var first = await container.ReplicaAsync();

        await KillAndAwaitRelaunchAsync(first);

        Func<Task>[] calls =
        [
            () => views.BuildViewAsync("status", CancellationToken.None),
            () => plugin.TryGetCapability<IPluginDiagnostics>()!.CollectAsync(CancellationToken.None),
            () => plugin.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None),
            () => ((IAsyncSourceRemovalDescriber)plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!).DescribeAsync("src-1", CancellationToken.None),
            () => plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!.OnSourcesRemovedAsync(new DeviceSourcesRemovedNotice(["a"], [], null), CancellationToken.None),
            () => plugin.TryGetCapability<IDiscoveryProvider>()!.DiscoverAsync(CancellationToken.None),
            () => plugin.TryGetCapability<IDeviceOnboardingProvider>()!.GetContextAsync(CancellationToken.None),
            () => plugin.TryGetCapability<IDeviceOnboardingProvider>()!.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None),
            () => plugin.TryGetCapability<IHttpEndpointPlugin>()!.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None),
            () => plugin.TryGetCapability<ICameraMediaSource>()!.GetMediaOriginAsync("cam-7", CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<ICameraPlaneIngestSource>()!.GetPlaneIngestAsync("cam-7", CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<ICameraWebRtcSource>()!.CanNegotiateAsync("plain", CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<ICameraWebRtcSource>()!.OpenWebRtcSessionAsync("plain", new CameraWebRtcSessionOptions(), new RecordingSignalSink(), CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<IAdapterTelemetryIngestor>()!.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage("dev-1", "Acme"), CancellationToken.None),
            () => plugin.TryGetCapability<IAdapterDataFrameIngestor>()!.IngestAdapterDataFrameAsync("vendor.frame", "{}", CancellationToken.None),
            () => plugin.TryGetCapability<IAdapterObservationConsumer>()!.ObserveAsync(new AdapterObservation(Workload, Guid.NewGuid(), 1, "vendor.frame", "{}", "msg-1", DateTimeOffset.UnixEpoch), CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<IAdapterObservationConsumer>()!.OnObservationGapAsync(new AdapterObservationGap(Workload, ObservationGapReason.OwnerIncomplete), CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!.CreateCheckpointAsync(Workload, CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<IAdapterObservationCheckpointSource>()!.RestoreCheckpointAsync(Workload, "{}", CancellationToken.None).AsTask(),
            () => plugin.TryGetCapability<IPluginDrainable>()!.CaptureStateAsync(CancellationToken.None),
            () => plugin.TryGetCapability<IPluginDrainable>()!.RestoreStateAsync([1], CancellationToken.None),
        ];
        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<PooledPluginCallException>().WaitAsync(Guard)).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        }

        views.Views.Should().ContainSingle();
        plugin.TryGetCapability<IDeviceSourceRemovalHandler>()!.DescribeSourceRemoval("src-1").Should().BeNull();
        plugin.TryGetCapability<IDiscoveryProvider>()!.ProviderType.Should().Be("fixture-mdns");

        RequireOk(await manager.RestartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        var again = (PooledPlugin)manager.GetPlugin(_instanceId)!;

        (await again.TryGetCapability<IPluginViewProvider>()!.BuildViewAsync("status", CancellationToken.None).WaitAsync(Guard)).Should().Be(new PluginViewContent("Markdown", "status"));
        (await again.TryGetCapability<IPluginDiagnostics>()!.CollectAsync(CancellationToken.None).WaitAsync(Guard))["fixture"].Should().Be(true);
        (await again.TryGetCapability<IPluginDiagnosticsView>()!.BuildViewAsync(CancellationToken.None).WaitAsync(Guard)).Should().NotBeNull();
        (await ((IAsyncSourceRemovalDescriber)again.TryGetCapability<IDeviceSourceRemovalHandler>()!).DescribeAsync("src-1", CancellationToken.None).WaitAsync(Guard)).Should().Be("Removes src-1");
        (await again.TryGetCapability<IDiscoveryProvider>()!.DiscoverAsync(CancellationToken.None).WaitAsync(Guard)).Should().HaveCount(2);
        var onboarding = again.TryGetCapability<IDeviceOnboardingProvider>()!;
        var context = await onboarding.GetContextAsync(CancellationToken.None).WaitAsync(Guard);
        (await onboarding.CompleteOnboardingAsync(Result, context, CancellationToken.None).WaitAsync(Guard)).Status.Should().Be(CommissionStatus.Commissioned);
        (await again.TryGetCapability<IHttpEndpointPlugin>()!.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None).WaitAsync(Guard)).Status.Should().Be(201);
    }

    private async Task KillAndAwaitRelaunchAsync(PoolReplica replica)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.Lost.Register(() => lost.TrySetResult());
        using (var child = Process.GetProcessById(replica.ProcessId))
        {
            child.Kill();
        }

        await lost.Task.WaitAsync(Guard);
        var relaunched = await container.ReplicaAsync();
        relaunched.ReplicaId.Should().NotBe(replica.ReplicaId);
    }
}

public sealed class PooledInstanceContractsEndToEndTestsOverWebSocket() : PooledInstanceContractsEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task The_instance_started_through_the_manager_runs_in_the_connecting_process_and_builds_a_view()
    {
        var probe = NewProbe();
        var plugin = await StartAsync(probe);

        await probe.WaitForLineAsync($"started {container.ConnectedProcess!.ProcessId}");
        (await plugin.TryGetCapability<IPluginViewProvider>()!.BuildViewAsync("status", CancellationToken.None).WaitAsync(Guard))
            .Should().Be(new PluginViewContent("Markdown", "status"));
    }
}
