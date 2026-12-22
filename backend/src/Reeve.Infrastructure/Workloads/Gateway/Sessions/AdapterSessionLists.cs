using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed record HeldAdapterSession(string ReplicaId, WorkloadSessionInfo Session);

internal sealed class AdapterSessionLists(IBackendReplicas replicas)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, AdapterSessionList> lists = new(StringComparer.Ordinal);
    private readonly Dictionary<ReplicaInfo, TaskCompletionSource> questions = [];

    public bool IsComplete
    {
        get
        {
            lock (gate)
            {
                return Others().All(HasList);
            }
        }
    }

    public Task OpenQuestions
    {
        get
        {
            lock (gate)
            {
                return Task.WhenAll(questions.Where(question => !HasList(question.Key)).Select(question => question.Value.Task));
            }
        }
    }

    public IReadOnlyList<HeldAdapterSession> Sessions
    {
        get
        {
            lock (gate)
            {
                return [.. lists.Values.Where(IsFromActiveReplica).SelectMany(list =>
                    list.Sessions.Select(session => new HeldAdapterSession(list.ReplicaId, session.ToSession())))];
            }
        }
    }

    public HeldAdapterSession? Newest(Guid instanceId) =>
        Sessions.Where(remote => remote.Session.InstanceId == instanceId).MaxBy(remote => remote.Session.ConnectedAtUtc);

    public bool Accept(AdapterSessionList list)
    {
        lock (gate)
        {
            if (!IsFromActiveReplica(list))
            {
                return false;
            }

            if (!lists.TryGetValue(list.ReplicaId, out var held)
                || (held.StartedAt, held.Version).CompareTo((list.StartedAt, list.Version)) < 0)
            {
                lists[list.ReplicaId] = list;
            }

            foreach (var question in questions.Where(question => HasList(question.Key)))
            {
                question.Value.TrySetResult();
            }

            return true;
        }
    }

    public IReadOnlyList<ReplicaInfo> OpenNewQuestions()
    {
        lock (gate)
        {
            var others = Others();
            foreach (var gone in questions.Keys.Except(others).ToArray())
            {
                questions.Remove(gone, out var question);
                question!.TrySetResult();
            }

            foreach (var gone in lists.Values.Where(list => !IsFromActiveReplica(list)).ToArray())
            {
                lists.Remove(gone.ReplicaId);
            }

            ReplicaInfo[] unasked = [.. others.Where(replica => !HasList(replica) && !questions.ContainsKey(replica))];
            foreach (var replica in unasked)
            {
                questions[replica] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return unasked;
        }
    }

    public void CloseQuestion(ReplicaInfo replica)
    {
        lock (gate)
        {
            questions.GetValueOrDefault(replica)?.TrySetResult();
        }
    }

    private ReplicaInfo[] Others() => [.. replicas.Active.Where(replica => replica.ReplicaId != replicas.Self.ReplicaId)];

    private bool HasList(ReplicaInfo replica) =>
        lists.TryGetValue(replica.ReplicaId, out var list) && list.StartedAt >= replica.StartedAt;

    private bool IsFromActiveReplica(AdapterSessionList list) =>
        Others().Any(replica => replica.ReplicaId == list.ReplicaId && replica.StartedAt == list.StartedAt);
}
