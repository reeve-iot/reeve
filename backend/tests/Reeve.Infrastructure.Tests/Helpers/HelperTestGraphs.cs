using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

internal static class HelperTestGraphs
{
    public static HelperGraphs Empty() => WithHelpers().Graphs;

    public static (HelperGraphs Graphs, FakeConfigView<HelperState> Helpers) WithHelpers(params (Guid Id, string Name, string[] Keys)[] helpers)
    {
        var view = new FakeConfigView<HelperState>(StateOf(helpers));
        var graphs = new HelperGraphs(
            view, new FakeConfigView<DeviceState>(DeviceState.Load([])), new RecordingHelperRequests(), NullLogger<HelperGraphs>.Instance);
        return (graphs, view);
    }

    public static HelperState StateOf(params (Guid Id, string Name, string[] Keys)[] helpers) =>
        HelperState.Load(
            helpers.Select(helper => new HelperRow(helper.Id, helper.Name, null)).ToArray(),
            helpers.SelectMany(helper => helper.Keys.Select(key => (helper.Id, key))).ToArray());
}
