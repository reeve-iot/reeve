using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using ReeveOwnedUnit = Reeve.Application.Abstractions.IOwnedUnit;

namespace Reeve.Infrastructure.Cluster.Units;

public sealed class ReeveUnit<TUnit>(
    TUnit unit,
    HeldUnitKinds held,
    TimeProvider time,
    ILogger<ReeveUnit<TUnit>> logger) : OwnedUnitHost(held, time, logger)
    where TUnit : class, ReeveOwnedUnit
{
    protected override Task StartCoreAsync(OwnedContext context, CancellationToken stop) => unit.StartAsync(stop);

    protected override Task StopCoreAsync() => unit.StopAsync(CancellationToken.None);
}
