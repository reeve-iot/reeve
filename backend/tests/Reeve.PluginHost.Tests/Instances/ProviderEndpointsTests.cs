using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class ProviderEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const string Passcode = "20202021-passcode-marker";

    public static TheoryData<string> Targets => new(
        DiscoveryTargets.Discover,
        OnboardingTargets.Context,
        OnboardingTargets.Complete,
        EndpointTargets.Handle);

    public static TheoryData<string> Statuses => new(Enum.GetNames<CommissionStatus>());

    private static readonly OnboardingResultWire Result = new(new NetworkLocationWire("192.0.2.10", 5540), Passcode, new DeviceDescriptorWire(4660, 22, 257));

    private static async Task<Guid> CreatedAsync(PoolRig rig, ProbeFile? probe = null, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, probe, config));
        return instance;
    }

    private static Task<Candidates> DiscoverAsync(PoolRig rig, Guid instance, CancellationToken cancellationToken = default) =>
        rig.CallAsync(DiscoveryTargets.Discover, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.Candidates, null, cancellationToken);

    private static Task<OnboardingContextWire> ContextAsync(PoolRig rig, Guid instance) =>
        rig.CallAsync(OnboardingTargets.Context, new InstanceRef(instance), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.OnboardingContextWire, null, CancellationToken.None);

    private static Task<CommissionResultWire> CompleteAsync(PoolRig rig, Guid instance, OnboardingContextWire context, CancellationToken cancellationToken = default) =>
        rig.CallAsync(
            OnboardingTargets.Complete,
            new OnboardingCompleteRequest(instance, Result, context),
            PoolPluginJson.Default.OnboardingCompleteRequest,
            PoolPluginJson.Default.CommissionResultWire,
            null,
            cancellationToken);

    private static Task<HttpResponseWire> HandleAsync(PoolRig rig, Guid instance, HttpRequestWire request, CancellationToken cancellationToken = default) =>
        rig.CallAsync(EndpointTargets.Handle, new HttpHandleRequest(instance, request), PoolPluginJson.Default.HttpHandleRequest, PoolPluginJson.Default.HttpResponseWire, null, cancellationToken);

    private static HttpRequestWire Request(string? body = "payload") =>
        new("POST", "/hook", "a=1", new Dictionary<string, string> { ["x-one"] = "1", ["accept"] = "text/plain" }, body);

    [Fact]
    public async Task A_discovery_answers_its_candidates_with_the_metadata_as_json()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("discovery", "candidates"));

        var answer = await Guarded.For(DiscoverAsync(rig, instance), "the discovery");

        answer.Items.Select(item => (item.Type, item.Identifier, item.SuggestedPluginTypeId)).Should().Equal(("mdns", "dev-1", "pool-fixture"), ("ssdp", "dev-2", null));
        var metadata = answer.Items[0].Metadata;
        metadata["host"].GetString().Should().Be("192.0.2.7");
        metadata["port"].GetInt32().Should().Be(8080);
        metadata["ratio"].GetDouble().Should().Be(0.5);
        metadata["secure"].GetBoolean().Should().BeTrue();
        metadata["none"].ValueKind.Should().Be(JsonValueKind.Null);
        metadata["nested"].GetProperty("a").GetInt32().Should().Be(1);
        metadata["raw"].GetArrayLength().Should().Be(2);
        answer.Items[1].Metadata.Should().BeEmpty();
    }

    [Fact]
    public async Task A_discovery_that_finds_nothing_answers_an_empty_list()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var answer = await Guarded.For(DiscoverAsync(rig, instance), "the discovery");

        answer.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_discovery_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("discovery", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => DiscoverAsync(rig, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("discovery refused");
    }

    [Fact]
    public async Task A_metadata_value_json_cannot_write_is_refused_naming_its_key_and_type()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("discovery", "unwritable"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => DiscoverAsync(rig, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("'broken'").And.Contain("System.Action");
        failure.Message.Should().NotContain("fine");
    }

    [Fact]
    public async Task A_metadata_value_whose_getter_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("discovery", "getter-throws"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => DiscoverAsync(rig, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("discovery getter refused");
    }

    [Fact]
    public async Task A_discovery_is_cancelled_with_the_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe, ("discovery", "wait"));
        using var cancel = new CancellationTokenSource();

        var call = DiscoverAsync(rig, instance, cancel.Token);
        await Guarded.For(probe.WaitForLineAsync("discover-waiting"), "the plugin to start the scan");
        await cancel.CancelAsync();
        var act = () => call;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(act).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("discover-cancelled"), "the plugin to see the cancellation");
    }

    [Fact]
    public async Task The_onboarding_context_has_no_dataset_unless_the_plugin_hands_one_out()
    {
        await using var rig = await PoolRig.StartAsync();
        var plain = await CreatedAsync(rig);
        var threaded = await CreatedAsync(rig, null, ("onboarding", "thread"));

        var none = await Guarded.For(ContextAsync(rig, plain), "the plain context");
        var thread = await Guarded.For(ContextAsync(rig, threaded), "the thread context");

        none.Thread.Should().BeNull();
        thread.Thread.Should().Be(new ThreadDatasetWire("0e080000000000010000", "border-agent-1"));
    }

    [Fact]
    public async Task An_onboarding_context_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("onboarding", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => ContextAsync(rig, instance)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("onboarding context refused");
    }

    [Fact]
    public async Task The_onboarding_context_comes_back_on_commission_as_it_went_out()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("onboarding", "thread"), ("commission", "echo"));

        var context = await Guarded.For(ContextAsync(rig, instance), "the context");
        var commissioned = await Guarded.For(CompleteAsync(rig, instance, context), "the commission");

        commissioned.NodeId.Should().Be("192.0.2.10:5540/4660-22-257");
        commissioned.FabricId.Should().Be($"{Passcode}|0e080000000000010000|border-agent-1");
        commissioned.Status.Should().Be(CommissionStatusWire.Commissioned);
    }

    [Fact]
    public async Task A_commission_without_a_dataset_reaches_the_plugin_without_one()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("commission", "echo"));

        var commissioned = await Guarded.For(CompleteAsync(rig, instance, new OnboardingContextWire(null)), "the commission");

        commissioned.FabricId.Should().Be($"{Passcode}|none|none");
    }

    [Theory]
    [MemberData(nameof(Statuses))]
    public async Task Every_commission_status_of_the_sdk_has_a_mirror(string status)
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("commission-status", status));

        var commissioned = await Guarded.For(CompleteAsync(rig, instance, new OnboardingContextWire(null)), "the commission");

        commissioned.Status.ToString().Should().Be(status);
        OnboardingWireMapping.ToSdk(commissioned.Status).ToString().Should().Be(status);
        Enum.GetNames<CommissionStatusWire>().Should().BeEquivalentTo(Enum.GetNames<CommissionStatus>());
    }

    [Fact]
    public async Task A_commission_that_throws_fails_the_call_without_the_passcode()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("commission", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CompleteAsync(rig, instance, new OnboardingContextWire(null))).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("commission refused").And.NotContain(Passcode);
    }

    [Fact]
    public async Task A_commission_is_cancelled_with_the_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe, ("commission", "wait"));
        using var cancel = new CancellationTokenSource();

        var call = CompleteAsync(rig, instance, new OnboardingContextWire(null), cancel.Token);
        await Guarded.For(probe.WaitForLineAsync("commission-waiting"), "the plugin to start the commission");
        await cancel.CancelAsync();
        var act = () => call;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(act).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("commission-cancelled"), "the plugin to see the cancellation");
    }

    [Fact]
    public async Task A_request_reaches_the_endpoint_and_its_answer_comes_back_member_for_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("http", "echo"));

        var answer = await Guarded.For(HandleAsync(rig, instance, Request()), "the request");

        answer.Status.Should().Be(201);
        answer.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["content-type"] = "text/plain", ["x-method"] = "POST" });
        answer.Body.Should().Be("POST|/hook|a=1|accept=text/plain,x-one=1|payload");
    }

    [Fact]
    public async Task A_request_without_query_or_body_reaches_the_endpoint_without_them()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("http", "echo"));

        var answer = await Guarded.For(HandleAsync(rig, instance, new HttpRequestWire("GET", "/", null, new Dictionary<string, string>(), null)), "the request");

        answer.Body.Should().Be("GET|/|none||none");
    }

    [Fact]
    public async Task The_default_endpoint_answers_the_path()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var answer = await Guarded.For(HandleAsync(rig, instance, Request()), "the request");

        answer.Status.Should().Be(200);
        answer.Headers.Should().BeEmpty();
        answer.Body.Should().Be("/hook");
    }

    [Fact]
    public async Task An_endpoint_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("http", "throw"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => HandleAsync(rig, instance, Request())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("http refused");
    }

    [Fact]
    public async Task An_answer_over_the_frame_is_refused_as_too_large()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, null, ("http", "huge"));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => HandleAsync(rig, instance, Request())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task A_request_is_cancelled_with_the_call()
    {
        await using var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await CreatedAsync(rig, probe, ("http", "wait"));
        using var cancel = new CancellationTokenSource();

        var call = HandleAsync(rig, instance, Request(), cancel.Token);
        await Guarded.For(probe.WaitForLineAsync("http-waiting"), "the plugin to start the request");
        await cancel.CancelAsync();
        var act = () => call;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(act).WaitAsync(HangGuard);
        await Guarded.For(probe.WaitForLineAsync("http-cancelled"), "the plugin to see the cancellation");
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, bare)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, Guid.NewGuid())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    private static Task CallOf(PoolRig rig, string target, Guid instance) => target switch
    {
        DiscoveryTargets.Discover => DiscoverAsync(rig, instance),
        OnboardingTargets.Context => ContextAsync(rig, instance),
        OnboardingTargets.Complete => CompleteAsync(rig, instance, new OnboardingContextWire(null)),
        _ => HandleAsync(rig, instance, Request()),
    };
}
