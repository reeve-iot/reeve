namespace Reeve.Api.Http;

public static class ReeveControllersSetup
{
    public static IMvcBuilder AddReeveControllers(this IServiceCollection services) =>
        services.AddControllers()
            .AddJsonOptions(options => options.JsonSerializerOptions.AllowDuplicateProperties = false);
}
