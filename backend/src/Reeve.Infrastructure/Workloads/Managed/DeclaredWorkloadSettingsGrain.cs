using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Workloads.Managed;

[Alias("reeve.backend.IDeclaredWorkloadSettingsGrain")]
public interface IDeclaredWorkloadSettingsGrain : IHomeSingletonGrain;

internal sealed class DeclaredWorkloadSettingsGrain(
    DeclaredWorkloadSettingsWriter writer,
    IApplicationClock clock,
    ILogger<DeclaredWorkloadSettingsGrain> logger) : HomeSingletonGrain(clock, logger), IDeclaredWorkloadSettingsGrain
{
    public const string Apply = "apply";

    private static readonly TimeSpan Period = TimeSpan.FromSeconds(60);

    protected override void Configure() => Every(Apply, Period, writer.ApplyAsync);
}
