using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Reeve.Api.Authentication;
using Reeve.Api.ExceptionHandling;
using Reeve.Api.Http;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Cluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;

namespace Reeve.Api.Registration;

internal static class ApiRegistration
{
    public static void AddReeveApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddReeveControllers();
        services.AddReeveResponseCompression();
        services.AddSingleton<Reeve.Api.Http.LeanDeviceListWriter>();
        services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = context =>
            {
                context.ProblemDetails.Instance = context.HttpContext.Request.Path;
                context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
            };
        });
        services.AddHttpContextAccessor();
        services.AddSingleton<Reeve.Application.Abstractions.IAcknowledgedWriteFollowUp, Reeve.Api.Http.ResponseCompletedFollowUp>();
        services.AddScoped<ICurrentUserAccessor, HttpContextCurrentUserAccessor>();
        services.AddReplicaRequestHandler<Reeve.Api.Diagnostics.ReplicaLogsHandler, Reeve.Application.ReplicaStatus.ReadReplicaLogs, Reeve.Contracts.SystemReplicaLogsResponse>();
        services.AddReeveRateLimits(configuration);
        services.AddEndpointsApiExplorer();
        services.AddReeveSwagger();
    }

    public static string[] AddReeveCors(this IServiceCollection services, IConfiguration configuration)
    {
        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (allowedOrigins.Length > 0)
        {
            services.AddCors(options =>
            {
                options.AddPolicy("AllowConfiguredOrigins", policy =>
                {
                    policy
                        .WithOrigins(allowedOrigins)
                        .WithMethods("GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS")
                        .WithHeaders("Authorization", "Content-Type", "Prefer")
                        .WithExposedHeaders(Reeve.Api.Controllers.WorkflowExecutionsController.AppliedFiltersHeader)
                        .AllowCredentials();
                });
            });
        }

        return allowedOrigins;
    }

    private static void AddReeveRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        var authRateLimitPermit = configuration.GetValue<int?>("RateLimiting:Auth:PermitLimit") ?? 10;
        var authRateLimitWindowSeconds = configuration.GetValue<int?>("RateLimiting:Auth:WindowSeconds") ?? 60;
        var blueprintSyncRateLimitPermit = configuration.GetValue<int?>("RateLimiting:BlueprintSync:PermitLimit") ?? 1;
        var blueprintSyncRateLimitWindowSeconds = configuration.GetValue<int?>("RateLimiting:BlueprintSync:WindowSeconds") ?? 60;

        var concurrencyMaxRequests = configuration.GetValue<int?>("RateLimiting:Concurrency:MaxConcurrentRequests") ?? 80;
        var concurrencyQueueLimit = configuration.GetValue<int?>("RateLimiting:Concurrency:QueueLimit") ?? 0;

        services.AddRateLimiter(options =>
        {
            static RateLimitPartition<string> Shared(HttpContext context, string policy, string partition, int permitLimit, TimeSpan window)
            {
                var storage = context.RequestServices.GetRequiredService<IRateLimitStorage>();
                var storageOptions = context.RequestServices.GetRequiredService<IOptions<RateLimitingStorageOptions>>().Value;
                var clock = context.RequestServices.GetRequiredService<ISystemClock>();
                var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
                return RateLimitingExtensions.GetDistributedFixedWindowPartition(
                    storage, storageOptions, clock, timeProvider, policy, partition, permitLimit, window);
            }

            static string UserOrAnonymous(HttpContext context) =>
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? context.User.FindFirst("sub")?.Value
                    ?? "anonymous";

            static string UserOrClient(HttpContext context) =>
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? context.User.FindFirst("sub")?.Value
                    ?? $"anonymous:{ClientAddress(context)}";

            static string ClientAddress(HttpContext context) => ClientAddressKey.From(context.Connection.RemoteIpAddress);

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                var path = context.Request.Path.Value ?? string.Empty;
                if ((path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) && !HealthDetailsAccess.CarriesCredential(context))
                    || path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetNoLimiter("health-and-metrics");
                }

                return RateLimitPartition.GetConcurrencyLimiter("global-concurrency", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = concurrencyMaxRequests,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = concurrencyQueueLimit,
                });
            });

            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "1";
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                await Task.CompletedTask;
            };
            options.AddPolicy("auth", context =>
                Shared(context, "auth", ClientAddress(context), authRateLimitPermit, TimeSpan.FromSeconds(authRateLimitWindowSeconds)));
            options.AddPolicy("webhooks", context =>
                Shared(context, "webhooks", context.GetRouteValue("webhookId")?.ToString() ?? "global", 5, TimeSpan.FromSeconds(10)));
            options.AddPolicy("blueprints-sync", context =>
                Shared(context, "blueprints-sync", context.GetRouteValue("id")?.ToString() ?? "global",
                    blueprintSyncRateLimitPermit, TimeSpan.FromSeconds(blueprintSyncRateLimitWindowSeconds)));
            options.AddPolicy("widgets-sync", context =>
                Shared(context, "widgets-sync", context.GetRouteValue("id")?.ToString() ?? "global", 1, TimeSpan.FromSeconds(60)));

            options.AddPolicy("discovery-scan", context =>
                Shared(context, "discovery-scan", UserOrAnonymous(context), 5, TimeSpan.FromHours(1)));

            options.AddPolicy("pat-create", context =>
                Shared(context, "pat-create", UserOrAnonymous(context), 5, TimeSpan.FromHours(1)));

            options.AddPolicy("password-change", context =>
                Shared(context, "password-change", UserOrAnonymous(context), 5, TimeSpan.FromMinutes(15)));

            options.AddPolicy("step-up-password", context =>
                Shared(context, "step-up-password", UserOrAnonymous(context), 5, TimeSpan.FromMinutes(15)));

            options.AddPolicy("blueprints-validate-all", context =>
                Shared(context, "blueprints-validate-all", UserOrClient(context), 1, TimeSpan.FromMinutes(1)));

            options.AddPolicy("plugin-sync", context =>
                Shared(context, "plugin-sync", UserOrClient(context), 10, TimeSpan.FromHours(1)));

            options.AddPolicy("2fa-verify", context =>
                Shared(context, "2fa-verify", ClientAddress(context), 100, TimeSpan.FromMinutes(1)));

            options.AddPolicy("2fa-enroll-verify", context =>
                Shared(context, "2fa-enroll-verify", UserOrClient(context), 10, TimeSpan.FromHours(1)));

            options.AddPolicy("2fa-step-up", context =>
                Shared(context, "2fa-step-up", UserOrAnonymous(context), 30, TimeSpan.FromHours(1)));

            options.AddPolicy("secrets-bind", context =>
                Shared(context, "secrets-bind", UserOrAnonymous(context), 60, TimeSpan.FromHours(1)));

            options.AddPolicy("2fa-webauthn-verify", context =>
                Shared(context, "2fa-webauthn-verify", ClientAddress(context), 100, TimeSpan.FromMinutes(1)));

            options.AddPolicy("2fa-webauthn-enroll-verify", context =>
                Shared(context, "2fa-webauthn-enroll-verify", UserOrClient(context), 10, TimeSpan.FromHours(1)));
        });
    }

    private static void AddReeveSwagger(this IServiceCollection services)
    {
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
            c.IncludeXmlComments(apiXmlPath);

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
}
