using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Tests.Shared;

internal sealed class FakeReplicaRequests : IReplicaRequests
{
    private readonly Dictionary<Type, Func<string, object, object>> answers = [];

    public List<(string ReplicaId, object Request)> Asked { get; } = [];

    public FakeReplicaRequests Answer<TRequest, TAnswer>(Func<string, TRequest, ReplicaAnswer<TAnswer>> answer)
        where TRequest : notnull
    {
        answers[typeof(TRequest)] = (replicaId, request) => answer(replicaId, (TRequest)request);
        return this;
    }

    public Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
        string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Asked.Add((replicaId, request!));
        return answers.TryGetValue(typeof(TRequest), out var answer)
            ? Task.FromResult((ReplicaAnswer<TAnswer>)answer(replicaId, request!))
            : throw new InvalidOperationException($"The test gave no answer for {typeof(TRequest).Name}.");
    }
}
