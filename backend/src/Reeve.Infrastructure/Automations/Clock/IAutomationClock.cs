using Orleans;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Automations.Clock;

[Alias("reeve.backend.IAutomationClock")]
public interface IAutomationClock : IHomeSingletonGrain;
