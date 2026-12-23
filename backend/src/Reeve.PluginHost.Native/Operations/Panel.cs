using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Views;
using Reeve.PluginNative;
using InstanceContracts = Reeve.PluginHost.Protocol.Plugins.InstanceContracts;

namespace Reeve.PluginHost.Native;

internal sealed class PanelOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.MenuGet, InstanceContracts.Navigation);
        operations.Answered(NativeOperations.ViewBuild, InstanceContracts.Views);
        operations.Answered(NativeOperations.DiagnosticsCollect, InstanceContracts.Diagnostics);
        operations.Answered(NativeOperations.DiagnosticsView, InstanceContracts.DiagnosticsView);
        operations.Answered(NativeOperations.NotificationSend, InstanceContracts.Output, InstanceContracts.NotificationSink);
        operations.Answered(NativeOperations.NotificationTest);
        operations.Answered(NativeOperations.DiscoveryScan, facts => Named(
            NativeOperations.DiscoveryScan, InstanceContracts.Discovery, ("discoveryProviderType", facts.DiscoveryProviderType)));
        operations.Answered(NativeOperations.OnboardingContext, facts => Named(
            NativeOperations.OnboardingContext,
            InstanceContracts.Onboarding,
            ("onboardingKind", facts.OnboardingKind),
            ("onboardingDisplayName", facts.OnboardingDisplayName)));
        operations.Answered(NativeOperations.OnboardingComplete);
        operations.Answered(NativeOperations.InputRedescribe, InstanceContracts.Input, InstanceContracts.InputRedescribe);
        operations.Answered(NativeOperations.InputDescribeRemoval, InstanceContracts.SourceRemoval);
        operations.Answered(NativeOperations.InputSourcesRemoved, InstanceContracts.SourceRemoval);
    }

    private static string[] Named(NativeOperation operation, string contract, params (string Name, string? Value)[] facts) =>
        facts.FirstOrDefault(fact => string.IsNullOrEmpty(fact.Value)).Name is { } missing
            ? throw new InvalidOperationException($"The plugin answers {operation.Name}, but its facts do not name '{missing}'.")
            : [contract];
}

internal sealed partial class NativePlugin :
    IPluginViewProvider,
    IPluginNavigationProvider,
    IPluginDiagnostics,
    IPluginDiagnosticsView,
    INotificationSink,
    IDiscoveryProvider,
    IDeviceOnboardingProvider,
    IDeviceSourceRemovalHandler
{
    public IReadOnlyCollection<PluginViewDescriptor> Views => Menu().Views ?? [];

    public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries => Menu().Navigation ?? [];

    public string ProviderType => type.Table.Facts.DiscoveryProviderType!;

    public string OnboardingKind => type.Table.Facts.OnboardingKind!;

    public string DisplayName => type.Table.Facts.OnboardingDisplayName!;

    public bool SupportsRedescribe => type.Answers(NativeOperations.InputRedescribe);

    public async Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) =>
        (await AskAsync(NativeOperations.ViewBuild, new ViewBuildRequest(viewId), ct).ConfigureAwait(false)).Content;

    public async Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct) =>
        (await AskAsync(NativeOperations.DiagnosticsCollect, Empty.Value, ct).ConfigureAwait(false)).Values.ToDictionary(pair => pair.Key, pair => (object?)pair.Value);

    async Task<DiagnosticsViewDescriptor?> IPluginDiagnosticsView.BuildViewAsync(CancellationToken ct) =>
        (await AskAsync(NativeOperations.DiagnosticsView, Empty.Value, ct).ConfigureAwait(false)).View;

    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        AskAsync(NativeOperations.NotificationSend, new NotificationRequest(title, message, level, userId), cancellationToken);

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        (await AskAsync(NativeOperations.NotificationTest, new NotificationRequest(title, message, level, userId), cancellationToken).ConfigureAwait(false)).Channels;

    public async Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
        (await AskAsync(NativeOperations.DiscoveryScan, Empty.Value, ct).ConfigureAwait(false)).Candidates;

    public Task<OnboardingContext> GetContextAsync(CancellationToken ct) =>
        AskAsync(NativeOperations.OnboardingContext, Empty.Value, ct);

    public Task<CommissionResult> CompleteOnboardingAsync(OnboardingResult result, OnboardingContext context, CancellationToken ct) =>
        AskAsync(NativeOperations.OnboardingComplete, new OnboardingCompleteRequest(result, context), ct);

    public string? DescribeSourceRemoval(string sourceId) =>
        type.Answers(NativeOperations.InputDescribeRemoval)
            ? AskAsync(NativeOperations.InputDescribeRemoval, new InputDescribeRemovalRequest(sourceId), CancellationToken.None).GetAwaiter().GetResult().Text
            : null;

    public Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken) =>
        type.Answers(NativeOperations.InputSourcesRemoved)
            ? AskAsync(NativeOperations.InputSourcesRemoved, new InputSourcesRemovedRequest(notice.RemovedSourceIds, [.. notice.RemainingSourceIds], notice.ActorUserId), cancellationToken)
            : Task.CompletedTask;

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct)
    {
        var answer = await AskAsync(NativeOperations.InputRedescribe, new InputRedescribeRequest(sourceId, options), ct).ConfigureAwait(false);
        return answer.Kind switch
        {
            RedescribeKind.Described => new RedescribeResult.Described(answer.Devices ?? [], answer.ReplacesSourceIds, answer.Replacements),
            RedescribeKind.Unreachable => new RedescribeResult.Unreachable(answer.Reason ?? throw new InvalidOperationException("The plugin answered Unreachable without 'reason'.")),
            RedescribeKind.NotOwner => new RedescribeResult.NotOwner(),
            _ => new RedescribeResult.NotSupported(answer.Reason),
        };
    }

    private MenuGetResponse Menu() => AskAsync(NativeOperations.MenuGet, Empty.Value, CancellationToken.None).GetAwaiter().GetResult();
}
