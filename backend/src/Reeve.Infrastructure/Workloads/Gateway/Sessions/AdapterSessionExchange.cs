using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed partial class AdapterSessionExchange(
    WorkloadSessionRegistry registry,
    IBackendReplicas replicas,
    IReplicaRequests requests,
    IClusterBus bus,
    IWorkloadReconcileNudge reconcile,
    TimeProvider time,
    ILogger<AdapterSessionExchange> logger) : IHostedService,
    IReplicaRequestHandler<AskAdapterSessions, AdapterSessionList>,
    IReplicaRequestHandler<SendAdapterCommand, AdapterCommandAnswer>
{
    internal static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(30);

    private readonly List<IDisposable> running = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        running.Add(bus.Subscribe<AdapterSessionList>(ClusterChannels.GatewaySessionLists, OnListAsync));
        running.Add(bus.Subscribe<WorkloadSessionTerminateNudge>(ClusterChannels.GatewaySessionTerminate, (terminate, ct) =>
            registry.CloseLocalAsync(terminate.InstanceId, terminate.Reason, ct)));
        registry.LocalSessionOpened += OnOpened;
        registry.LocalSessionClosed += OnClosed;
        replicas.Changed += AskUnknownReplicas;
        AskUnknownReplicas();
        running.Add(time.CreateTimer(_ => _ = PublishAsync(null), null, PublishInterval, PublishInterval));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        replicas.Changed -= AskUnknownReplicas;
        registry.LocalSessionOpened -= OnOpened;
        registry.LocalSessionClosed -= OnClosed;
        running.ForEach(item => item.Dispose());
        running.Clear();
        return Task.CompletedTask;
    }

    public Task<AdapterSessionList> HandleAsync(AskAdapterSessions request, CancellationToken ct) => Task.FromResult(registry.ListLocal());

    public async Task<AdapterCommandAnswer> HandleAsync(SendAdapterCommand request, CancellationToken ct) =>
        AdapterCommandAnswer.From(await registry.SendHereAsync(request.WorkloadId, request.ToCommand(), request.AwaitResponseFor, ct).ConfigureAwait(false));

    private Task OnListAsync(AdapterSessionList list, CancellationToken cancellationToken) =>
        registry.Others.Accept(list) ? registry.CloseSupersededAsync(list, cancellationToken) : Task.CompletedTask;

    private void OnOpened(WorkloadSessionInfo session)
    {
        _ = PublishAsync(session.SessionId);
        _ = ReconcileAsync(session.InstanceId);
    }

    private void OnClosed(WorkloadSessionInfo session)
    {
        _ = PublishAsync(null);
        _ = ReconcileAsync(session.InstanceId);
    }

    private void AskUnknownReplicas()
    {
        foreach (var replica in registry.Others.OpenNewQuestions())
        {
            _ = AskAsync(replica);
        }
    }

    private async Task AskAsync(ReplicaInfo replica)
    {
        try
        {
            var answer = await requests.AskAsync<AskAdapterSessions, AdapterSessionList>(
                replica.ReplicaId, new AskAdapterSessions(), WorkloadSessionRegistry.QuestionWait, CancellationToken.None).ConfigureAwait(false);
            if (answer is ReplicaAnswer<AdapterSessionList>.Answered { Value: var list })
            {
                registry.Others.Accept(list);
            }
            else
            {
                LogNotAnswered(logger, null, replica.ReplicaId);
            }
        }
        catch (Exception exception)
        {
            LogNotAnswered(logger, exception, replica.ReplicaId);
        }
        finally
        {
            registry.Others.CloseQuestion(replica);
        }
    }

    private async Task PublishAsync(Guid? openedSessionId)
    {
        try
        {
            await bus.PublishAsync(ClusterChannels.GatewaySessionLists, registry.ListLocal(openedSessionId)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, exception);
        }
    }

    private async Task ReconcileAsync(Guid instanceId)
    {
        try
        {
            await reconcile.NudgeInstanceAsync(instanceId, WorkloadReconcileReasons.Presence).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReconcileFailed(logger, exception, instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replica {ReplicaId} did not say which adapter sessions it holds; its next list tells.")]
    private static partial void LogNotAnswered(ILogger logger, Exception? exception, string replicaId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This replica's adapter sessions could not be sent to the others; the next list repairs it.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session change of workload {InstanceId} could not ask for a reconcile; the periodic pass repairs it.")]
    private static partial void LogReconcileFailed(ILogger logger, Exception exception, Guid instanceId);
}
