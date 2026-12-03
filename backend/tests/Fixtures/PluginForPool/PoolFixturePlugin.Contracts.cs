using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Views;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin :
    IPluginViewProvider,
    IPluginNavigationProvider,
    IInstanceActionFlowProvider,
    IPluginDiagnostics,
    IPluginDiagnosticsView,
    IDiscoveryProvider,
    IDeviceOnboardingProvider,
    IHttpEndpointPlugin,
    IDeviceSourceRemovalHandler
{
    private int _menuReads;

    public IReadOnlyCollection<PluginViewDescriptor> Views =>
        MenuMember<IReadOnlyCollection<PluginViewDescriptor>>("views", () => [new PluginViewDescriptor("status", $"Status {_menuReads}")]);

    public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        MenuMember<IReadOnlyCollection<PluginNavEntryDescriptor>>("navigation", () => [new PluginNavEntryDescriptor($"Status {_menuReads}", "status")]);

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows =>
        MenuMember<IReadOnlyCollection<IInstanceActionFlow>>("actions", () => [new FixtureActionFlow($"Pair {_menuReads}", FlowLog)]);

    public string ProviderType => Fact("fixture-mdns");

    public string OnboardingKind => Fact("fixture-kind");

    string IDeviceOnboardingProvider.DisplayName => Fact("Fixture onboarding");

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["fixture"] = true });

    Task<DiagnosticsViewDescriptor?> IPluginDiagnosticsView.BuildViewAsync(CancellationToken ct) =>
        Task.FromResult<DiagnosticsViewDescriptor?>(new DiagnosticsViewDescriptor("Markdown", "fixture"));

    Task<PluginViewContent?> IPluginViewProvider.BuildViewAsync(string viewId, CancellationToken ct) =>
        Task.FromResult<PluginViewContent?>(new PluginViewContent("Markdown", viewId));

    public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DiscoveredCandidate>>([]);

    public Task<OnboardingContext> GetContextAsync(CancellationToken ct) => Task.FromResult(new OnboardingContext());

    public Task<CommissionResult> CompleteOnboardingAsync(OnboardingResult result, OnboardingContext context, CancellationToken ct) =>
        Task.FromResult(new CommissionResult("node", "fabric", CommissionStatus.Commissioned));

    public Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct) =>
        Task.FromResult(new HttpEndpointResponse(200, new Dictionary<string, string>(), request.Path));

    public Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken) => Task.CompletedTask;

    private T MenuMember<T>(string member, Func<T> read)
    {
        Interlocked.Increment(ref _menuReads);
        var mode = Setting($"{member}-mode", "");
        if (mode == "throw")
        {
            throw new InvalidOperationException($"{member} refused");
        }

        if (mode == "hang")
        {
            Probe($"{member}-entered");
            WaitForFile(_config["menu-gate"]);
        }

        return read();
    }

    private string Fact(string value)
    {
        if (Setting("facts", "") == "probe")
        {
            Probe("fact-read");
        }

        return Setting("facts", "") == "throw" ? throw new InvalidOperationException("facts refused") : value;
    }

    private sealed class FixtureActionFlow(string label, FixtureFlowLog log) : IInstanceActionFlow
    {
        public string ActionId => "pair";

        public string Label => label;

        public string? RequiredClientCapability => "camera";

        public ConfigFlowStep StartStep => new() { Id = "start", Title = "Pair", Mode = ConfigFlowStepMode.Form };

        public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken) =>
            await FixtureFlowSteps.RunAsync(stepId, answers, context.PriorStepAnswers, context.HostServices, log, $"{context.FlowId}|{context.UserId}|{context.PluginInstanceId}|{context.ActionId}", null, cancellationToken)
            ?? new ConfigFlowResult.Finish([]);

        public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
        {
            log.Add($"{flowId}:{reason}");
            return ValueTask.CompletedTask;
        }
    }
}
