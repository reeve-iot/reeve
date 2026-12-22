using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class RowPassStampProbeTests : PluginInstanceManagerExitTestBase
{
    private readonly ScriptedRowStore _starts = new() { Cooperative = false };
    private readonly HeldLoadStore _rows;
    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    public RowPassStampProbeTests() => _rows = new HeldLoadStore(_starts);

    [Fact]
    public async Task A_start_that_stamps_while_the_pass_reads_counts_as_behind()
    {
        var manager = NewManager(new StubFactory());
        var reconciler = new PluginInstanceRowReconciler(manager,
            NullLogger<PluginInstanceRowReconciler>.Instance);
        var id = Guid.NewGuid();
        var pass = RowPass.RunAsync(manager, reconciler, _rows.LoadAsync);
        await _rows.Entered.Task.WaitAsync(ScriptedRowStore.Guard);
        var start = manager.StartInstanceWithResultAsync(id, default);
        var firstRead = await _starts.NextReadAsync();
        _rows.Load.TrySetResult(new Dictionary<Guid, PluginInstanceRow> { [id] = new(TypeId, true, 2) });
        var outcome = await pass.WaitAsync(ScriptedRowStore.Guard);
        var superseded = firstRead.Token.IsCancellationRequested;
        firstRead.Release(new(TypeId, true, 1));
        if (superseded)
        {
            var restartRead = await _starts.NextReadAsync();
            restartRead.Release(new(TypeId, true, 2));
        }
        await start.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        outcome.Acted.Should().Be(1, "the start read may predate the row revision seen by the pass");
        superseded.Should().BeTrue();
    }

    private sealed class HeldLoadStore(ScriptedRowStore inner) : IPluginInstanceRowStore
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<IReadOnlyDictionary<Guid, PluginInstanceRow>> Load { get; }
            = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct)
            => inner.LoadEnabledAsync(ct);

        internal async Task<IReadOnlyDictionary<Guid, PluginInstanceRow>> LoadAsync(
            IReadOnlyCollection<Guid> ids, CancellationToken ct)
        {
            Entered.TrySetResult();
            return await Load.Task;
        }

        public Task<PluginInstanceRow?> LoadForStartAsync(Guid id, PluginConfig? generation, CancellationToken ct)
            => inner.LoadForStartAsync(id, generation, ct);
    }
}
