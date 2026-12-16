using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerSyncServingTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly AutomationTriggerReloader _reloader = TestTriggerSync.Reloader();
    private readonly FakeSource _source = new();
    private readonly RecordingFactory _pulse = new();

    private TriggerSyncRunner Runner()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        return new TriggerSyncRunner(
            scopes, new TriggerPluginRegistry([_pulse], []),
            Substitute.For<IWorkflowEngine>(), _reloader, new SafeModeState(false, null),
            NullLogger<TriggerSyncRunner>.Instance, TestTriggerRunDispatcher.Unstarted(),
            TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, _source, TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
    }

    [Fact]
    public async Task A_lane_on_a_replica_that_does_not_serve_arms_nothing_and_arms_once_it_serves_without_waiting_for_the_backstop()
    {
        var runner = Runner();
        using var cts = new CancellationTokenSource();
        var loop = runner.RunSyncLoopAsync(TriggerLoop.Leader, backstop: TimeSpan.FromMinutes(10), cts.Token);

        await _source.Parked.Task.WaitAsync(Patience);
        _pulse.Armed.Should().BeEmpty();

        _source.Input = new TriggerSyncInput([Row()], _ => true);
        _source.Serve();

        await WaitUntilAsync(() => _pulse.Armed.Count == 1);

        cts.Cancel();
        await loop.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_cycle_skipped_for_not_serving_keeps_the_forced_type_restarts()
    {
        _reloader.RequestTypeRestartHere("Pulse");

        var served = await Runner().RunCycleAsync(CancellationToken.None);

        served.Should().BeFalse();
        _reloader.PendingTypeRestartCount.Should().Be(1);
    }

    private static TriggerSyncRow Row() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Pulse", "{}", Guid.NewGuid(), null, false, Guid.NewGuid());

    private static Task WaitUntilAsync(Func<bool> condition) => Spin.UntilAsync(condition, Patience);

    private sealed class FakeSource : ITriggerSyncSource
    {
        private readonly TaskCompletionSource _serving = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TriggerSyncInput? Input { get; set; }
        public TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Serve() => _serving.TrySetResult();

        public Task<TriggerSyncInput?> TryReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_serving.Task.IsCompleted ? Input : null);

        public async Task WaitUntilServingAsync(TimeSpan bound, CancellationToken cancellationToken)
        {
            Parked.TrySetResult();
            await _serving.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class RecordingFactory : ITriggerPluginFactory
    {
        private readonly List<RecordingPlugin> _armed = [];

        public List<RecordingPlugin> Armed
        {
            get { lock (_armed) return [.. _armed.Where(plugin => plugin.IsRunning)]; }
        }

        public string TriggerTypeId => "Pulse";
        public string DisplayName => TriggerTypeId;
        public string Description => TriggerTypeId;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        {
            var plugin = new RecordingPlugin();
            lock (_armed) _armed.Add(plugin);
            return plugin;
        }
    }

    private sealed class RecordingPlugin : ITriggerPlugin
    {
        public bool IsRunning { get; private set; }

        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
