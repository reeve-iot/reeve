using Orleans;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

internal sealed record HomeSingleton(string Name, Func<IGrainFactory, IHomeSingletonGrain> Find);
