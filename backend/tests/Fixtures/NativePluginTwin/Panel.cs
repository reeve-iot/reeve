using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Views;

namespace NativePluginTwin;

public sealed partial class TwinPlugin :
    IPluginViewProvider,
    IPluginNavigationProvider,
    IPluginDiagnostics,
    IPluginDiagnosticsView,
    INotificationSink,
    IDiscoveryProvider,
    IDeviceOnboardingProvider,
    IDeviceSourceRemovalHandler
{
    public IReadOnlyCollection<PluginViewDescriptor> Views =>
        OfMenu<PluginViewDescriptor>(new("status", "Status"), new("log", "Protokoll – 日誌"));

    public IReadOnlyCollection<PluginNavEntryDescriptor> NavigationEntries =>
        OfMenu<PluginNavEntryDescriptor>(new("Status", "status", "gauge"), new("Log", "log"));

    public string ProviderType => "suite-lan";

    public string OnboardingKind => "suite-kind";

    public string DisplayName => "Suite onboarding";

    public bool SupportsRedescribe => true;

    public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct) => viewId switch
    {
        "status" => Task.FromResult<PluginViewContent?>(new("suite-status", """{"view":"status","text":"Grüße <b>"}""")),
        "none" => Task.FromResult<PluginViewContent?>(null),
        _ => throw Failed(viewId),
    };

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct) =>
        config.GetValueOrDefault("diagnostics") == "fail"
            ? throw Failed("diagnostics")
            : Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>
            {
                ["count"] = 3,
                ["list"] = new List<object?> { 1, "two", null },
                ["nested"] = new Dictionary<string, object?> { ["inner"] = false },
                ["nothing"] = null,
                ["on"] = true,
                ["ratio"] = 0.25,
                ["text"] = "Grüße",
            });

    Task<DiagnosticsViewDescriptor?> IPluginDiagnosticsView.BuildViewAsync(CancellationToken ct) =>
        config.GetValueOrDefault("diagnostics") switch
        {
            "fail" => throw Failed("diagnostics"),
            "none" => Task.FromResult<DiagnosticsViewDescriptor?>(null),
            _ => Task.FromResult<DiagnosticsViewDescriptor?>(new("suite-diagnostics", """{"ok":true}""")),
        };

    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        if (title.StartsWith("fail", StringComparison.Ordinal))
        {
            throw Failed(title);
        }

        host.Logger.LogInformation("Notified {Notification}", Written(title, message, level, userId));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        title.StartsWith("fail", StringComparison.Ordinal)
            ? throw Failed(title)
            : Task.FromResult<IReadOnlyCollection<NotificationChannelResult>>(
                [new("good", true, null), new("bad", false, Written(title, message, level, userId))]);

    Task<IReadOnlyList<DiscoveredCandidate>> IDiscoveryProvider.DiscoverAsync(CancellationToken ct) => config.GetValueOrDefault("discovery") switch
    {
        "fail" => throw Failed("discovery"),
        "none" => Task.FromResult<IReadOnlyList<DiscoveredCandidate>>([]),
        _ => Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(
        [
            new("suite-lan", "192.0.2.10:80", "suite", new Dictionary<string, object?> { ["channels"] = 2, ["model"] = "A1", ["secure"] = false, ["serial"] = null }),
            new("suite-lan", "192.0.2.11:80", null, new Dictionary<string, object?>()),
        ]),
    };

    public Task<OnboardingContext> GetContextAsync(CancellationToken ct) => config.GetValueOrDefault("thread") switch
    {
        "fail" => throw Failed("thread"),
        "none" => Task.FromResult(new OnboardingContext()),
        "anonymous" => Task.FromResult(new OnboardingContext { Thread = new ThreadOperationalDataset("0e08") }),
        _ => Task.FromResult(new OnboardingContext { Thread = new ThreadOperationalDataset("0e08", "border-1") }),
    };

    public Task<CommissionResult> CompleteOnboardingAsync(OnboardingResult result, OnboardingContext context, CancellationToken ct) => result.Passcode switch
    {
        "failed" => Task.FromResult(new CommissionResult("", "", CommissionStatus.Failed)),
        "interview" => Task.FromResult(new CommissionResult("n", "f", CommissionStatus.NodeJoinedInterviewIncomplete)),
        "throw" => throw Failed("complete"),
        _ => Task.FromResult(new CommissionResult(
            $"{result.NetworkLocation.IpAddress}:{result.NetworkLocation.Port}|{result.Passcode}|{result.DeviceDescriptor.VendorId}-{result.DeviceDescriptor.ProductId}-{result.DeviceDescriptor.DeviceType}",
            $"{context.Thread?.OperationalDatasetTlv ?? "-"}|{context.Thread?.BorderAgentId ?? "-"}",
            CommissionStatus.Commissioned)),
    };

    public string? DescribeSourceRemoval(string sourceId) => sourceId switch
    {
        "plain" => null,
        "fail" => throw Failed("describe"),
        _ => $"Removing {sourceId} forgets its key.",
    };

    public Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken)
    {
        if (notice.RemovedSourceIds is ["fail"])
        {
            throw Failed("removed");
        }

        host.Logger.LogInformation(
            "Removed {Removed}, left {Remaining}, by {Actor}",
            string.Join(',', notice.RemovedSourceIds),
            string.Join(',', notice.RemainingSourceIds),
            notice.ActorUserId?.ToString() ?? "-");
        return Task.CompletedTask;
    }

    public ValueTask<RedescribeResult> RedescribeDeviceAsync(string sourceId, RedescribeOptions options, CancellationToken ct) => sourceId switch
    {
        "gone" => new(new RedescribeResult.Unreachable($"interview {(options.Interview ? "true" : "false")}, history {(options.IncludeHistory ? "true" : "false")}")),
        "foreign" => new(new RedescribeResult.NotOwner()),
        "fixed" => new(new RedescribeResult.NotSupported()),
        "fixed-why" => new(new RedescribeResult.NotSupported("Too old")),
        "fail" => throw Failed("redescribe"),
        "bare" => new(new RedescribeResult.Described([])),
        _ => new(new RedescribeResult.Described(
            [new DiscoveredLightDevice(sourceId, "Lamp", null, new DiscoveredToggleFeature("isOn", "Power", true))],
            ["old"],
            [new SourceChannelReplacement("old", "old/1", sourceId, 2) { OldChannelNumber = 1 }])),
    };

    private T[] OfMenu<T>(params T[] entries) => config.GetValueOrDefault("menu") switch
    {
        "fail" => throw Failed("menu"),
        "empty" => [],
        _ => entries,
    };

    private static string Written(string title, string message, string? level, Guid? userId) =>
        $"{title}|{message}|{level ?? "-"}|{userId?.ToString() ?? "-"}";

    private static Exception Failed(string what) => what switch
    {
        "fail-argument" => new ArgumentException("A bad argument."),
        "fail-unsupported" => new NotSupportedException("Not supported here."),
        _ => new InvalidOperationException($"Failed on purpose: {what}."),
    };
}
