using Orleans.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed record BackendSiloExtension(Action<ISiloBuilder> Extend);
