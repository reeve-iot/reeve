using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Helpers.Reconciling;

public static class HelpersConfigGroup
{
    public static IServiceCollection AddHelpersConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<HelperRows, HelperState>(
            ConfigGroup.Helpers,
            HelperStateLoader.Parts,
            (rows, _) => HelperState.Load(rows.Helpers, rows.Dependencies));
}
