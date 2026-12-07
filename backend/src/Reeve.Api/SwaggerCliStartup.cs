using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Reeve.Api;

public sealed class Startup
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddControllers();
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("reeve", new OpenApiInfo { Title = "Reeve API", Version = "1.0.0" });

            c.SchemaFilter<Reeve.Api.Swagger.RecordParameterValidationSchemaFilter>();

            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Description = "Enter a personal access token (pat_...) without the 'Bearer ' prefix. Browser sessions use the session cookie.",
                Name = "Authorization",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
            });

            c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecuritySchemeReference("Bearer", hostDocument: document, externalResource: null),
                    []
                }
            });

            var apiXmlFile = $"{typeof(Program).Assembly.GetName().Name}.xml";
            var apiXmlPath = Path.Combine(AppContext.BaseDirectory, apiXmlFile);
            if (File.Exists(apiXmlPath))
            {
                c.IncludeXmlComments(apiXmlPath);
            }

            var contractsXmlFile = "Reeve.Contracts.xml";
            var contractsXmlPath = Path.Combine(AppContext.BaseDirectory, contractsXmlFile);
            if (File.Exists(contractsXmlPath))
            {
                c.IncludeXmlComments(contractsXmlPath);
            }

            var apiContractsXmlPath = Path.Combine(AppContext.BaseDirectory, "Reeve.Api.Contracts.xml");
            if (File.Exists(apiContractsXmlPath))
            {
                c.IncludeXmlComments(apiContractsXmlPath);
            }
        });
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment _)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapControllers());
    }
}
