using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Reeve.Infrastructure.Security;

public static class EgressAttributionHttpClientBuilderExtensions
{
    public static IHttpClientBuilder AddEgressAttribution(this IHttpClientBuilder builder, string subsystemTag)
    {
        builder.Services.TryAddSingleton<OpenEgressAlerts>();
        return builder.AddHttpMessageHandler(sp =>
            new EgressAttributionHandler(subsystemTag, sp.GetRequiredService<IBlockedEgressRecorder>(),
                sp.GetRequiredService<OpenEgressAlerts>()));
    }
}
