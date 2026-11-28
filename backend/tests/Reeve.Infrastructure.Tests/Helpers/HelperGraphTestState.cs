using Reeve.Cluster;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using NSubstitute;

namespace Reeve.Infrastructure.Tests.Helpers;

internal sealed class HelperGraphTestState
{
    private readonly FakeGenerationStore store = new();
    private readonly PinControl generations;
    private readonly Dictionary<Guid, string> names = [];
    private readonly Dictionary<Guid, HashSet<string>> dependencies = [];
    private long build;

    internal HelperGraphTestState() => generations = new PinControl(store);

    internal HelperGraphs Graphs { get; } = new(new TestQueue(), new TestClock(DateTimeOffset.UtcNow),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<HelperGraphs>.Instance);
    internal IClusterGenerations Generations => generations;
    internal IClusterScopeAccessor Scopes { get; } = CreateScopes();
    internal HelperGraphView View => new(generations, Graphs);
    internal CountingRunner Runner { get; } = new();

    internal bool RefusePins { set => generations.RefusePins = value; }

    internal IGeneration? PinnedGeneration { set => generations.Pinned = value; }

    internal IGeneration? CurrentGeneration => store.Current;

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
        var helpers = HelperState.Load(helperRows, dependencyRows);
        var devices = DeviceState.Load(names.Select(pair => new DeviceRow(pair.Key, pair.Value, "Light", null, [])).ToArray(), ++build, 0);
        store.Publish((HelperReconciler.Type, helpers), (DeviceReconciler.Type, devices));
    }

    private static IClusterScopeAccessor CreateScopes()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.BeginUnitOfWork().Returns(Substitute.For<IClusterScopeHandle>());
        return scopes;
    }

    private sealed class PinControl(FakeGenerationStore inner) : IClusterGenerations
    {
        public bool RefusePins { get; set; }
        public IGeneration? Pinned { get; set; }
        public IGeneration? Current => inner.Current;
        public IGeneration? TryPin() => RefusePins ? null : Pinned ?? inner.TryPin();
    }

    internal sealed class CountingRunner : IConfigActionRunner
    {
        public int Calls { get; private set; }

        public Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<bool>(cancellationToken);
            Calls++;
            return RunAsync(action, cancellationToken);
        }

        private static async Task<bool> RunAsync(Func<CancellationToken, Task> action, CancellationToken token)
        {
            await action(token);
            return true;
        }
    }

    private sealed class TestQueue : Reeve.Application.Helpers.IHelperEvaluationQueue
    {
        public int Count => 0;
        public void Enqueue(Reeve.Application.Helpers.HelperEvaluationRequest request) { }
        public ValueTask<Reeve.Application.Helpers.HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
