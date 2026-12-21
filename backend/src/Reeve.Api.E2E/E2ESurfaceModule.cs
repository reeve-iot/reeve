using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Reeve.Application.Abstractions;

[assembly: Reeve.Api.E2ESurfaceModule(typeof(Reeve.Api.E2E.E2ESurfaceModule))]

namespace Reeve.Api.E2E;

public sealed class E2ESurfaceModule : IE2ESurfaceModule
{
    private const string GitHubClientName = "github";

    public void AddTo(IServiceCollection services)
    {
        services.AddMvcCore().AddApplicationPart(typeof(TestController).Assembly);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TestableSystemClock>();
        services.RemoveAll<ISystemClock>();
        services.AddSingleton<ISystemClock>(sp => sp.GetRequiredService<TestableSystemClock>());
        services.AddScoped<E2ETestClock>();

        services.AddTransient<E2EPluginAssetFixtureHandler>();
        services.Configure<HttpClientFactoryOptions>(GitHubClientName, options =>
            options.HttpMessageHandlerBuilderActions.Add(builder =>
                builder.AdditionalHandlers.Insert(0, builder.Services.GetRequiredService<E2EPluginAssetFixtureHandler>())));
    }
}
