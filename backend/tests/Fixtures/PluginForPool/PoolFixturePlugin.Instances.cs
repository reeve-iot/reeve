using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Views;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private const int HugeDiagnosticsLength = 2 * 1024 * 1024;

    private string MenuLabel() => Setting("menu-label", "") == "huge" ? new string('x', 10_000) : $"Status {_menuReads}";

    public string? DescribeSourceRemoval(string sourceId)
    {
        Probe($"describe:{sourceId}");
        return Setting("describe", "") switch
        {
            ThrowSetting => throw new InvalidOperationException("describe refused"),
            "none" => null,
            "padded" => $"  Removes {sourceId}  ",
            _ => $"Removes {sourceId}",
        };
    }

    private async Task<PluginViewContent?> BuildFixtureViewAsync(string viewId, CancellationToken cancellationToken)
    {
        switch (viewId)
        {
            case "none":
                return null;
            case ThrowSetting:
                throw new InvalidOperationException("view refused");
            case "wait":
                Probe("view-waiting");
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Probe("view-cancelled");
                    throw;
                }

                return null;
            default:
                return new PluginViewContent("Markdown", viewId);
        }
    }

    private IReadOnlyDictionary<string, object?> CollectFixtureDiagnostics() =>
        Setting("diagnostics", "") switch
        {
            ThrowSetting => throw new InvalidOperationException("diagnostics refused"),
            "nested" => new Dictionary<string, object?>
            {
                ["fixture"] = true,
                ["outer"] = new Dictionary<string, object?>
                {
                    ["apiKey"] = "nested-secret",
                    ["items"] = new List<object?> { new Dictionary<string, object?> { ["password"] = "listed-secret", ["name"] = "kept" } },
                },
            },
            "huge" => new Dictionary<string, object?> { ["blob"] = new string('x', HugeDiagnosticsLength) },
            "getter-throws" => new Dictionary<string, object?> { ["broken"] = new ThrowingGetterValue() },
            "unwritable" => new Dictionary<string, object?> { ["fine"] = 1, ["broken"] = new Action(() => { }) },
            _ => new Dictionary<string, object?> { ["fixture"] = true },
        };

    private DiagnosticsViewDescriptor? BuildFixtureDiagnosticsView() =>
        Setting("diagnostics-view", "") switch
        {
            "none" => null,
            ThrowSetting => throw new InvalidOperationException("diagnostics view refused"),
            _ => new DiagnosticsViewDescriptor("Markdown", "fixture"),
        };

    private void RecordRemoval(DeviceSourcesRemovedNotice notice) =>
        Probe($"removed:{string.Join(",", notice.RemovedSourceIds)}|{string.Join(",", notice.RemainingSourceIds)}|{notice.ActorUserId}");

    private sealed class ThrowingGetterValue
    {
        public string Name => throw new ApplicationException("diagnostics getter refused");
    }
}
