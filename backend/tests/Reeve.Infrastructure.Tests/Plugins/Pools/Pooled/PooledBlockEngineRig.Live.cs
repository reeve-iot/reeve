using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed partial class PooledBlockEngineRig
{
    private readonly RecordingAuditSink sharedAudit = new();

    public RecordingAuditSink Audit => sharedAudit;

    private void GrantAuditToSubscribers() =>
        Host = () =>
        {
            var fakes = PoolHostFakes.Create(disposable: true);
            fakes.Host.AuditSink.Returns((IPluginAuditSink)sharedAudit);
            return fakes.Host;
        };

    public async Task<SeededTrigger> AddTriggerAsync(string triggerTypeId, params (string Name, string Value)[] config)
    {
        var automationId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var db = NewDb();
        db.Automations.Add(new Automation(automationId, $"automation-{automationId:N}", null, workflowId, null, true, false, userId, now));
        db.AutomationTriggers.Add(new AutomationTrigger(triggerId, automationId, triggerTypeId, PooledLiveParts.ConfigurationJson(config), true, now));
        await db.SaveChangesAsync();
        return new SeededTrigger(automationId, triggerId, workflowId);
    }

    public Guid UserId => userId;

    public IPluginIssueRegistry IssueRegistryFor(Guid instanceId) =>
        new PluginIssueRegistry(
            instanceId, runs.GetRequiredService<IServiceScopeFactory>(), runs.GetRequiredService<ISystemClock>(),
            Container.Services.GetRequiredService<ILoggerFactory>().CreateLogger("IssueRegistry"),
            Substitute.For<IAuditWriter>(), Live!.Bus);

    public Task SyncAsync() => Live!.SyncAsync();

    public async Task InstallPartsAsync(PooledPartsOwner owner)
    {
        var swap = Registrar.Prepare(owner, owner.Version);
        swap.Blocks!.Complete([], null, RegistryCommits.Immediate);
        swap.Triggers!.Complete([], null, RegistryCommits.Immediate);
        await swap.AlertSubscribers!.CompleteAsync([], null, RegistryCommits.Immediate, CancellationToken.None).WaitAsync(Guard);
    }

    public async Task UninstallAsync(string pluginTypeId)
    {
        var scopes = new ObservedReleases(Container.Services.GetRequiredService<IPooledScopes>());
        new PooledTypeRelease(
            scopes, InertTypeVerification.Instance, Registrar, Live!.TriggerRegistry, Live.Reloader,
            Container.Services.GetRequiredService<ILoggerFactory>().CreateLogger<PooledTypeRelease>())
            .Release(pluginTypeId);
        await Live.Bus.WithdrawOwnedAsync(pluginTypeId).WaitAsync(Guard);
        await scopes.Released.WaitAsync(Guard);
    }

    public async Task<PoolReplica> KillAndAwaitRelaunchAsync()
    {
        if (Container.Options.Transport == PoolTransport.WebSocket)
        {
            throw new InvalidOperationException("A pool that connects over the WebSocket is not relaunched; this rig kills and relaunches only the child pool.");
        }

        var killed = await Container.ReplicaAsync();
        var launches = Container.Launcher.Launched.Count;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        killed.Lost.Register(() => lost.TrySetResult());
        Container.KillPool(killed);
        await lost.Task.WaitAsync(Guard);
        await Container.Launcher.WaitForLaunchesAsync(launches + 1).WaitAsync(Guard);
        return await Container.ReplicaAsync();
    }

    private sealed class ObservedReleases(IPooledScopes inner) : IPooledScopes
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Released => released.Task;

        public Task<PooledScope> OpenAsync(PooledScopeRequest request, CancellationToken cancellationToken) =>
            inner.OpenAsync(request, cancellationToken);

        public async Task ReleaseTypeAsync(string pluginTypeId, CancellationToken cancellationToken)
        {
            try
            {
                await inner.ReleaseTypeAsync(pluginTypeId, cancellationToken);
            }
            finally
            {
                released.TrySetResult();
            }
        }
    }
}

internal sealed class RecordingAuditSink : IPluginAuditSink
{
    private readonly Lock gate = new();
    private readonly List<(string Action, object? Metadata)> entries = [];
    private readonly List<(Func<string, bool> Matches, TaskCompletionSource Signal)> waiting = [];

    public IReadOnlyList<(string Action, object? Metadata)> Entries
    {
        get
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    public IReadOnlyList<string> Actions => [.. Entries.Select(entry => entry.Action)];

    public Task WaitForAsync(string action) => WaitForAsync(candidate => candidate == action);

    public Task WaitForAsync(Func<string, bool> matches)
    {
        lock (gate)
        {
            if (entries.Any(entry => matches(entry.Action)))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((matches, signal));
            return signal.Task.WaitAsync(PoolHostContainer.Guard);
        }
    }

    public Task WriteAsync(
        string action, string entityType, Guid? entityId = null, Guid? actorUserId = null, object? metadata = null,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            entries.Add((action, metadata));
            foreach (var entry in waiting.Where(entry => entry.Matches(action)).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        return Task.CompletedTask;
    }
}
