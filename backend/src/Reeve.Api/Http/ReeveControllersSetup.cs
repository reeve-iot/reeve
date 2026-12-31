using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.Infrastructure.Automations;

namespace Reeve.Api.Http;

public static class ReeveControllersSetup
{
    public static IMvcBuilder AddReeveControllers(this IServiceCollection services)
    {
        services.ConfigureHttpJsonOptions(options => AcceptOlderExportFiles(options.SerializerOptions));
        return services.AddControllers(options => options.Filters.Add<ProblemDetailsRequestContextFilter>())
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.AllowDuplicateProperties = false;
                AcceptOlderExportFiles(options.JsonSerializerOptions);
            });
    }

    private static void AcceptOlderExportFiles(JsonSerializerOptions options) =>
        options.TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(WorkflowExportFiles.IgnoreRemovedMembers);
}
