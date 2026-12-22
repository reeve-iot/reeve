using Orleans;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.HealthAlerts;

[Alias("reeve.backend.IHealthAlertsGrain")]
public interface IHealthAlertsGrain : IHomeSingletonGrain;
