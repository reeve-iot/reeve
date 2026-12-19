using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class PooledAlertRig : IAsyncDisposable
{
    public const string SubscriberName = "Fixture.Alerts.FixtureSubscriber";

    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly CancellationTokenSource teardown = new();
    private readonly List<PooledAlertSubscriber> subscribers = [];
    private int delivered;

    private PooledAlertRig()
    {
    }

    public ScopeRig Scopes { get; private set; } = null!;

    public PooledPartsOwner Owner { get; private set; } = null!;

    public RecordingLog<PooledAlertSubscriber> Log { get; } = new();

    public ConcurrentQueue<(AlertActivateRequest Request, Guid BindingId)> Activated { get; } = new();

    public ConcurrentQueue<(RepairsIssueRaisedEvent Alert, Guid BindingId)> Delivered { get; } = new();

    public Func<AlertActivateRequest, Guid, CancellationToken, Task>? OnActivate { get; set; }

    public Func<AlertDeliveryRequest, Guid, CancellationToken, Task>? OnDeliver { get; set; }

    public PooledAlertSubscribers Factory => new(new SessionTypeScopes(Scopes.Scopes), Scopes.Assignments, () => NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>(), () => NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Envelope.IPoolObserverRegistrations>(), Scopes.Time, Scopes.Loggers);

    public static async Task<PooledAlertRig> StartAsync()
    {
        var rig = new PooledAlertRig();
        rig.Scopes = await ScopeRig.StartAsync(extraTargets: rig.RegisterTargets);
        rig.Owner = new PooledPartsOwner(ScopeRig.TypeId, rig.Scopes.NewAssembly([1, 2, 3]), "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        return rig;
    }

    public static RepairsIssueRaisedEvent Alert(string code, string message = "Something went wrong.", string? fixHint = null) => new(
        IssueId: Guid.NewGuid(),
        PluginInstanceId: Guid.NewGuid(),
        Code: code,
        Severity: "Error",
        Message: message,
        FixHint: fixHint,
        RepairFlowId: null,
        RaisedAtUtc: DateTimeOffset.UtcNow);

    public PluginAlertSubscriberType Entry(string name = SubscriberName, PooledPartsOwner? owner = null) =>
        new(typeof(PooledAlertSubscriber), ScopeRig.TypeId, PluginManifestPermissions.Empty) { Name = name, Pooled = owner ?? Owner };

    public PooledAlertSubscriber NewSubscriber(IPluginHostServices? host = null, string name = SubscriberName, ILogger<PooledAlertSubscriber>? log = null)
    {
        var subscriber = new PooledAlertSubscriber(
            Owner, name, host ?? PoolHostFakes.Create().Host, new SessionTypeScopes(Scopes.Scopes), Scopes.Assignments, () => NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>(), () => NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Envelope.IPoolObserverRegistrations>(), Scopes.Time, log ?? Log);
        lock (gate)
        {
            subscribers.Add(subscriber);
        }

        return subscriber;
    }

    public Task WaitForDeliveriesAsync(int count)
    {
        lock (gate)
        {
            if (delivered >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task.WaitAsync(Guard);
        }
    }

    public Task CancelHeldHandlersAsync() => teardown.CancelAsync();

    public async ValueTask DisposeAsync()
    {
        await teardown.CancelAsync();
        PooledAlertSubscriber[] held;
        lock (gate)
        {
            held = [.. subscribers];
        }

        foreach (var subscriber in held)
        {
            await subscriber.DisposeAsync().AsTask().WaitAsync(Guard);
        }

        await Scopes.DisposeAsync().AsTask().WaitAsync(Guard);
        teardown.Dispose();
    }

    private void RegisterTargets(PoolSession session)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        session.Handle(AlertTargets.Activate, PoolPluginJson.Default.AlertActivateRequest, empty, async (request, context, cancellationToken) =>
        {
            var bindingId = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            Activated.Enqueue((request, bindingId));
            if (OnActivate is { } hook)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, teardown.Token);
                await hook(request, bindingId, linked.Token);
            }

            return new PoolEmpty();
        });
        session.Handle(AlertTargets.Deliver, PoolPluginJson.Default.AlertDeliveryRequest, empty, async (request, context, cancellationToken) =>
        {
            var bindingId = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            Delivered.Enqueue((request.Alert, bindingId));
            Raise();
            if (OnDeliver is { } hook)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, teardown.Token);
                await hook(request, bindingId, linked.Token);
            }

            return new PoolEmpty();
        });
    }

    private void Raise()
    {
        lock (gate)
        {
            delivered++;
            foreach (var entry in waiting.Where(entry => delivered >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }
    }
}
