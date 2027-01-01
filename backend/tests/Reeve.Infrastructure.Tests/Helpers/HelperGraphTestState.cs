using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class HelperGraphTestState
{
    private readonly FakeConfigView<HelperState> helpers = new();
    private readonly FakeConfigView<DeviceState> devices = new();
    private readonly Dictionary<Guid, string> names = [];
    private readonly Dictionary<Guid, HashSet<string>> dependencies = [];

    internal HelperGraphTestState() => Graphs = new HelperGraphs(helpers, devices, new RecordingHelperRequests(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<HelperGraphs>.Instance);

    internal HelperGraphs Graphs { get; }

    internal IConfigView<HelperState> Helpers => helpers;

    internal void Name(Guid id, string name)
    {
        names[id] = name;
        Publish();
    }

    internal void SetDependencies(Guid helperId, IEnumerable<string> keys)
    {
        dependencies[helperId] = new HashSet<string>(keys, StringComparer.Ordinal);
        Publish();
    }

    private void Publish()
    {
        var helperRows = dependencies.Keys.Select(id => new HelperRow(id, id.ToString("N"), null)).ToArray();
        var dependencyRows = dependencies.SelectMany(pair => pair.Value.Select(key => (pair.Key, key))).ToArray();
        helpers.Publish(HelperState.Load(helperRows, dependencyRows));
        devices.Publish(DeviceState.Load(names.Select(pair => new DeviceRow(pair.Key, pair.Value, "Light", null, [])).ToArray()));
    }
}
