using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Helpers.Reconciling;

public static class HelpersConfigGroup
{
    public static IServiceCollection AddHelpersConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<(List<HelperRow> Helpers, List<(Guid HelperId, string Key)> Dependencies), HelperState>(
            ConfigGroup.Helpers,
            (read, ct) => HelperStateLoader.LoadAsync(read.Db, ct),
            (rows, _) => HelperState.Load(rows.Helpers, rows.Dependencies));
}
