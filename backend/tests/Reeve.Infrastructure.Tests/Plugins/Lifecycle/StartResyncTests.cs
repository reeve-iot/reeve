using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class StartResyncTests : PluginInstanceManagerExitTestBase
{
    private static readonly PluginInstanceRow EnabledRow = new(TypeId, true, 1);
    private readonly ScriptedRowStore _rows = new();
    private readonly RecordingResync _resync = new();

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("start_resync_" + Guid.NewGuid().ToString("N")));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        services.AddSingleton<IWorkloadSessionResyncRequester>(_resync);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    private PluginInstanceManager Manager()
    {
        var manager = NewManager(new StubFactory());
        _records.MarkBootFinished();
        return manager;
    }

    private async Task<CallResult> StartAsync(PluginInstanceManager manager, Guid id)
    {
        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        return await start.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_start_that_lands_asks_the_sessions_for_a_snapshot()
    {
        var manager = Manager(); var id = Guid.NewGuid();

        var result = await StartAsync(manager, id);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        await _resync.AskedAsync(1).WaitAsync(ScriptedRowStore.Guard);
        _resync.Asked.Should().Equal(id);
    }

    [Fact]
    public async Task A_recovery_start_that_lands_asks_the_sessions_for_a_snapshot()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        _rows.EnabledRows = [(id, TypeId)];

        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);

        manager.IsInstanceRunning(id).Should().BeTrue();
        await _resync.AskedAsync(1).WaitAsync(ScriptedRowStore.Guard);
        _resync.Asked.Should().Equal(id);
    }

    [Fact]
    public async Task A_start_the_convergence_walk_requests_asks_the_sessions_for_a_snapshot()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        IPluginInstanceStarter starter = manager;

        starter.TryRequestStart(id, out var completion).Should().BeTrue();
        (await _rows.NextReadAsync()).Release(EnabledRow);
        var answer = await completion.WaitAsync(ScriptedRowStore.Guard);

        answer.Result.Should().BeOfType<CallResult.Ok>(answer.Result.ToString());
        await _resync.AskedAsync(1).WaitAsync(ScriptedRowStore.Guard);
        _resync.Asked.Should().Equal(id);
    }

    [Fact]
    public async Task A_restart_that_lands_asks_again()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        await StartAsync(manager, id);

        var restart = manager.RestartInstanceAsync(id, default);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await restart.WaitAsync(ScriptedRowStore.Guard);

        await _resync.AskedAsync(2).WaitAsync(ScriptedRowStore.Guard);
        _resync.Asked.Should().Equal(id, id);
    }

    [Fact]
    public async Task A_start_of_an_instance_that_runs_already_asks_nothing_more()
    {
        var manager = Manager(); var id = Guid.NewGuid();
        await StartAsync(manager, id);
        await _resync.AskedAsync(1).WaitAsync(ScriptedRowStore.Guard);

        var again = await manager.StartInstanceWithResultAsync(id, default).WaitAsync(ScriptedRowStore.Guard);
        IPluginInstanceStarter starter = manager;
        starter.TryRequestStart(id, out var walk).Should().BeFalse("a running copy is not started again");
        await walk.WaitAsync(ScriptedRowStore.Guard);

        again.Should().BeOfType<CallResult.Ok>();
        _rows.Reads.Should().Be(1, "neither request reached a start");
        _resync.Asked.Should().Equal(id);
    }

    [Fact]
    public async Task A_start_that_lands_nothing_asks_nothing()
    {
        var manager = Manager(); var id = Guid.NewGuid();

        var start = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(null);
        var result = await start.WaitAsync(ScriptedRowStore.Guard);

        result.Should().NotBeOfType<CallResult.Ok>();
        manager.IsInstanceRunning(id).Should().BeFalse();
        _resync.Asked.Should().BeEmpty();
    }

    private sealed class RecordingResync : IWorkloadSessionResyncRequester
    {
        private readonly object _gate = new();
        private readonly List<Guid> _asked = [];
        private readonly List<(int Count, TaskCompletionSource Done)> _waiters = [];

        public IReadOnlyList<Guid> Asked
        {
            get { lock (_gate) return _asked.ToArray(); }
        }

        public Task AskedAsync(int count)
        {
            lock (_gate)
            {
                if (_asked.Count >= count)
                    return Task.CompletedTask;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, done));
                return done.Task;
            }
        }

        public ValueTask<int> RequestResyncAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _asked.Add(pluginInstanceId);
                foreach (var waiter in _waiters.Where(waiter => _asked.Count >= waiter.Count).ToList())
                {
                    waiter.Done.TrySetResult();
                    _waiters.Remove(waiter);
                }
            }

            return ValueTask.FromResult(1);
        }
    }
}
