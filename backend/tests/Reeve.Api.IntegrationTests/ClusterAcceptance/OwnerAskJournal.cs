using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class OwnerAskJournal
{
    private readonly ConcurrentQueue<(OwnerKey Key, string Kind)> asked = new();

    public IReadOnlyList<(OwnerKey Key, string Kind)> Asked => [.. asked];

    public IReadOnlyList<OwnerKey> AskedOf(string kind) => [.. asked.Where(entry => entry.Kind == kind).Select(entry => entry.Key)];

    public void Record(IServiceCollection services)
    {
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(IOwnerRouter));
        services.Remove(original);
        services.AddSingleton<IOwnerRouter>(provider => new RecordingOwnerRouter((IOwnerRouter)original.ImplementationFactory!(provider), asked));
    }

    private sealed class RecordingOwnerRouter(IOwnerRouter inner, ConcurrentQueue<(OwnerKey Key, string Kind)> asked) : IOwnerRouter
    {
        public TimeSpan SendOverhead => inner.SendOverhead;

        public Task<OwnerAnswer> AskOwnerAsync(OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken)
        {
            asked.Enqueue((key, kind));
            return inner.AskOwnerAsync(key, kind, payload, budget, cancellationToken);
        }
    }
}
