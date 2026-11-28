using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class InjectedReconcilerFault(string aggregateType)
    : Exception($"A fault was injected into the reconciler of '{aggregateType}'.");

public sealed class ReconcilerFaults
{
    private readonly ConcurrentDictionary<string, bool> armed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> attempts = new(StringComparer.Ordinal);

    public void Fail(string aggregateType) => armed[aggregateType] = true;

    public void Clear(string aggregateType) => armed.TryRemove(aggregateType, out _);

    public void ClearAll() => armed.Clear();

    public bool IsFailing(string aggregateType) => armed.ContainsKey(aggregateType);

    public int Attempts(string aggregateType) => attempts.GetValueOrDefault(aggregateType);

    internal void Enter(string aggregateType)
    {
        attempts.AddOrUpdate(aggregateType, 1, (_, count) => count + 1);
        if (armed.ContainsKey(aggregateType))
        {
            throw new InjectedReconcilerFault(aggregateType);
        }
    }

    public static void Install(IServiceCollection services)
    {
        services.TryAddSingleton<ReconcilerFaults>();
        for (var i = 0; i < services.Count; i++)
        {
            var original = services[i];
            if (original.ServiceType != typeof(IReconciler) || original.IsKeyedService)
            {
                continue;
            }

            services[i] = ServiceDescriptor.Singleton<IReconciler>(provider =>
                new FaultableReconciler(Resolve(provider, original), provider.GetRequiredService<ReconcilerFaults>()));
        }
    }

    private static IReconciler Resolve(IServiceProvider provider, ServiceDescriptor descriptor) =>
        (IReconciler)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));
}

internal sealed class FaultableReconciler(IReconciler inner, ReconcilerFaults faults) : IReconciler
{
    public string AggregateType => inner.AggregateType;

    public Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        faults.Enter(AggregateType);
        return inner.ReconcileAsync(context, cancellationToken);
    }
}
