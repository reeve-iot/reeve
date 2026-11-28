using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Core;
using Reeve.Workloads.Core.HealthGate;
using Reeve.Workloads.Core.Update;
using Reeve.Workloads.DependencyInjection;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public static class PresenceSessionSeamRegistration
{
    public static ReeveWorkloadsHostPorts UseReeveSessionSeams(this ReeveWorkloadsHostPorts ports)
    {
        ArgumentNullException.ThrowIfNull(ports);

        ports.Services.TryAddSingleton<WorkloadPresenceReader>();
        return ports
            .Use<IWorkloadHealthContributor, PresenceHealthContributor>(ServiceLifetime.Singleton)
            .Use<IRolloutCertifier, PresenceRolloutCertifier>(ServiceLifetime.Singleton)
            .Use<IWorkloadExternalLiveness, PresenceExternalLiveness>(ServiceLifetime.Singleton)
            .Use<IObservedWorkloadVersionReader, PresenceObservedVersionReader>(ServiceLifetime.Singleton);
    }
}
