using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Xunit;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;
using OnboardingCompleteRequest = Reeve.PluginHost.Protocol.Plugins.OnboardingCompleteRequest;
using ViewBuildRequest = Reeve.PluginHost.Protocol.Plugins.ViewBuildRequest;

namespace Reeve.PluginHost.Native.Tests;

public sealed class PanelTests(NativeBuild build) : BehaviourTests(build)
{
    private static readonly Guid User = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static PoolPluginJson Json => PoolPluginJson.Default;

    [Theory]
    [InlineData("full", "Protokoll – 日誌")]
    [InlineData("empty", "\"views\":[],\"navigation\":[]")]
    [InlineData("fail", "\"member\":\"navigation\",\"exceptionType\":\"InvalidOperationException\"")]
    public async Task The_menu_of_an_instance_is_read_when_it_starts_and_when_the_pool_asks(string menu, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync(("menu", menu));
            await MenuAsync(plugin);
        })).Count(line => line.StartsWith("answer", StringComparison.Ordinal) && line.Contains(expected)).Should().Be(2);

    [Theory]
    [InlineData("own-failure", "LAMP_BROKEN")]
    [InlineData("unnamed", NativeErrorCodes.InvalidJson)]
    public async Task A_menu_that_cannot_be_read_fails_with_its_code(string menu, string code)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync(("menu", menu));

        (await MenuAsync(plugin))!.Failures.Should().Contain(new MenuFailure(MenuFailure.Views, code));
    }

    [Theory]
    [InlineData("status")]
    [InlineData("none")]
    [InlineData("unknown")]
    [InlineData("fail-argument")]
    [InlineData("fail-unsupported")]
    public Task A_view_is_built(string view) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(ViewTargets.Build, new ViewBuildRequest(Side.InstanceId, view), Json.ViewBuildRequest, Json.ViewAnswer);
        });

    [Theory]
    [InlineData("full", "\"nested\":{\"inner\":false}")]
    [InlineData("none", "\"view\":null")]
    [InlineData("fail", "Failed on purpose: diagnostics.")]
    public async Task Diagnostics_are_collected_and_shown(string diagnostics, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync(("diagnostics", diagnostics));
            await OfInstanceAsync(plugin, DiagnosticsTargets.Collect, Json.DiagnosticsData);
            await OfInstanceAsync(plugin, DiagnosticsTargets.View, Json.DiagnosticsViewAnswer);
        })).Should().Contain(line => line.Contains(expected));

    [Theory]
    [InlineData("Wäsche", "warning", true)]
    [InlineData("Wäsche", null, false)]
    [InlineData("fail", null, false)]
    [InlineData("fail-argument", null, false)]
    [InlineData("fail-unsupported", null, false)]
    public Task A_notification_is_sent_and_tested(string title, string? level, bool toUser) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            var request = new NotifyRequest(Side.InstanceId, title, "Fertig", level, toUser ? User : null);
            await plugin.CallAsync(SinkTargets.Notify, request, Json.NotifyRequest, PoolProtocolJson.Default.PoolEmpty);
            await plugin.CallAsync(SinkTargets.TestNotify, request, Json.NotifyRequest, Json.TestNotifyResponse);
        });

    [Theory]
    [InlineData("full")]
    [InlineData("none")]
    [InlineData("fail")]
    public Task Devices_that_could_be_added_are_found(string discovery) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync(("discovery", discovery));
            await OfInstanceAsync(plugin, DiscoveryTargets.Discover, Json.Candidates);
        });

    [Theory]
    [InlineData("full")]
    [InlineData("anonymous")]
    [InlineData("none")]
    [InlineData("fail")]
    public Task An_app_gets_what_it_needs_to_bring_in_a_device(string thread) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync(("thread", thread));
            await OfInstanceAsync(plugin, OnboardingTargets.Context, Json.OnboardingContextWire);
        });

    [Theory]
    [InlineData("1234", true, "border-1")]
    [InlineData("1234", true, null)]
    [InlineData("1234", false, null)]
    [InlineData("failed", false, null)]
    [InlineData("interview", false, null)]
    [InlineData("throw", false, null)]
    public Task A_device_that_an_app_brought_in_is_taken_over(string passcode, bool thread, string? borderAgent) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            var result = new OnboardingResultWire(new NetworkLocationWire("192.0.2.20", 5540), passcode, new DeviceDescriptorWire(1, 2, 256));
            await plugin.CallAsync(
                OnboardingTargets.Complete,
                new OnboardingCompleteRequest(Side.InstanceId, result, new OnboardingContextWire(thread ? new ThreadDatasetWire("0e08", borderAgent) : null)),
                Json.OnboardingCompleteRequest,
                Json.CommissionResultWire);
        });

    [Theory]
    [InlineData("lamp-1")]
    [InlineData("plain")]
    [InlineData("fail")]
    public Task What_a_removal_does_at_the_vendor_is_described(string source) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(RemovalTargets.Describe, new RemovalDescribeRequest(Side.InstanceId, source), Json.RemovalDescribeRequest, Json.RemovalNotice);
        });

    [Theory]
    [InlineData("lamp-1", true)]
    [InlineData("lamp-1", false)]
    [InlineData("fail", false)]
    public Task An_instance_hears_which_devices_were_removed(string source, bool byUser) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(
                RemovalTargets.Removed,
                new SourcesRemovedRequest(Side.InstanceId, [source], ["lamp-2", "lamp-3"], byUser ? User : null),
                Json.SourcesRemovedRequest,
                PoolProtocolJson.Default.PoolEmpty);
        });

    [Theory]
    [InlineData("lamp-1", false, false)]
    [InlineData("bare", false, false)]
    [InlineData("gone", true, false)]
    [InlineData("gone", false, true)]
    [InlineData("foreign", false, false)]
    [InlineData("fixed", false, false)]
    [InlineData("fixed-why", false, false)]
    [InlineData("fail", false, false)]
    public Task A_device_is_described_again(string source, bool interview, bool history) =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.CallAsync(
                InputTargets.Redescribe,
                new RedescribeRequest(Side.InstanceId, source, new RedescribeOptions(interview, history)),
                Json.RedescribeRequest,
                Json.RedescribeAnswer);
        });

    [Fact]
    public void An_instance_can_only_do_what_its_plugin_answers()
    {
        Contracts(NativeOperations.ViewBuild).Should().Equal(InstanceContracts.Views);
        Contracts(NativeOperations.NotificationSend).Should().Equal(InstanceContracts.Output, InstanceContracts.NotificationSink);
        Contracts(NativeOperations.InputCommandRaw).Should().Equal(InstanceContracts.Input);
        Contracts(NativeOperations.InputRedescribe).Should().Equal(InstanceContracts.Input, InstanceContracts.InputRedescribe);
        Contracts(NativeOperations.InputSourcesRemoved, NativeOperations.InputDescribeRemoval).Should().Equal(InstanceContracts.SourceRemoval);
    }

    [Fact]
    public void Discovery_and_onboarding_need_their_names_in_the_facts()
    {
        FluentActions.Invoking(() => Contracts(NativeOperations.DiscoveryScan)).Should().Throw<InvalidOperationException>().WithMessage("*discoveryProviderType*");
        FluentActions.Invoking(() => Contracts(NativeOperations.OnboardingContext)).Should().Throw<InvalidOperationException>().WithMessage("*onboardingKind*");
    }

    private static IReadOnlyList<string> Contracts(params NativeOperation[] answered) =>
        new OperationRegistry(OperationGroups.All).ContractsOf(answered.Select(operation => operation.Name), new NativePluginFacts());

    private static Task<InstanceMenu?> MenuAsync(Side plugin) =>
        OfInstanceAsync(plugin, LifecycleTargets.Menu, Json.InstanceMenu);

    private static Task<TResponse?> OfInstanceAsync<TResponse>(Side plugin, string target, JsonTypeInfo<TResponse> answer) =>
        plugin.CallAsync(target, new InstanceRef(Side.InstanceId), Json.InstanceRef, answer);
}
