using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Reeve.Api.ClusterHost;
using Reeve.Api.Configuration;
using Reeve.Api.Pools;
using Reeve.Api.Routing;
using Reeve.Api.Workloads;
using ReeveWorkflow.EntityFrameworkCore;
using Serilog;

namespace Reeve.Api.Registration;

internal static class Pipeline
{
    public static void UseReevePipeline(this WebApplication app, string[] allowedOrigins)
    {
        app.UseSerilogRequestLogging(options => options.GetLevel = ApiRequestLogLevel.GetLevel);
        app.UseSecurityHeaders();

        if (allowedOrigins.Length > 0)
        {
            app.UseCors("AllowConfiguredOrigins");
        }

        app.UseReeveCluster();
        app.UseMiddleware<SafeModeFenceMiddleware>();

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/reeve/swagger.json", "Reeve API");
                c.RoutePrefix = "swagger";
            });
        }

        app.UseClientAddress(app.Configuration, app.Logger);
        app.UseExceptionHandler();
        app.UseProblemDetailsForEmptyErrors();
        app.UseHttpsRedirection();
        app.UseResponseCompression();

        app.UseWebSockets(new Microsoft.AspNetCore.Builder.WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(25)
        });

        app.UseMiddleware<Reeve.Api.Authentication.CrossSiteSessionRequestMiddleware>((object)allowedOrigins);
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();

        app.MapReeveWorkflowApi();
        app.MapReeveWorkflowBlockApi();
        app.MapReeveWorkflowExpressionApi();
        app.MapReeveWorkflowPortTypesApi();

        app.MapGet("/version", (Reeve.Application.Versioning.IAppVersionProvider appVersion) =>
                Results.Ok(new { version = appVersion.InformationalVersion }))
            .AllowAnonymous()
            .AllowWhenFenced()
            .SkipReadIndex();
    }

    public static void MapReeveEndpoints(this WebApplication app, bool prometheusEnabled)
    {
        app.MapEndpointPlugins();

        app.MapUpdateHubs();
        app.MapWorkloadGateway();
        app.MapPoolCluster();
        app.MapMatterBridgeMedia();
        app.MapDiagnosticsHubs();
        app.MapReeveHealth();
        app.MapReeveClusterSkips("/api/admin/cluster/skips")
            .RequireAuthorization(Reeve.Domain.Permissions.PermissionCodes.HomeManage);
        app.MapReeveClusterStatus("/api/admin/cluster/status")
            .RequireAuthorization(Reeve.Domain.Permissions.PermissionCodes.HomeManage);
        app.MapReeveMetrics(prometheusEnabled);
    }

    private static void UseSecurityHeaders(this WebApplication app)
    {
        var securityHeadersOptions = app.Services.GetRequiredService<IOptions<SecurityHeadersOptions>>().Value;
        app.Use(async (context, next) =>
        {
            void Apply(IHeaderDictionary headers)
            {
                headers.Append("X-Content-Type-Options", "nosniff");
                headers.Append("X-Frame-Options", "DENY");
                headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");
                headers.Append("Permissions-Policy", "geolocation=(self), microphone=(), camera=()");
                headers.Append("Content-Security-Policy", securityHeadersOptions.Csp);

                if (app.Environment.IsProduction())
                {
                    headers.Append("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
                }
            }

            Apply(context.Response.Headers);

            context.Response.OnStarting(() =>
            {
                if (!context.Response.Headers.ContainsKey("X-Content-Type-Options"))
                {
                    Apply(context.Response.Headers);
                }

                return Task.CompletedTask;
            });

            await next();
        });
    }

    private static void UseProblemDetailsForEmptyErrors(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            await next();

            var response = context.Response;
            if (HttpMethods.IsHead(context.Request.Method) || response.HasStarted
                || !string.IsNullOrWhiteSpace(response.ContentType) || response.ContentLength is > 0
                || response.StatusCode < StatusCodes.Status400BadRequest)
            {
                return;
            }

            var detail = response.StatusCode == StatusCodes.Status404NotFound
                ? "The requested endpoint was not found."
                : null;
            var title = ReasonPhrases.GetReasonPhrase(response.StatusCode);
            var problem = CreateProblemDetails(context, response.StatusCode,
                string.IsNullOrWhiteSpace(title) ? "An error occurred." : title, detail);
            await response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
        });
    }

    private static void MapReeveMetrics(this WebApplication app, bool prometheusEnabled)
    {
        var metricsEndpoint = TelemetryConfig.MapPrometheusScrapingEndpoint(app, prometheusEnabled);
        if (metricsEndpoint is null)
        {
            return;
        }

        metricsEndpoint.AllowWhenFenced().SkipReadIndex();
        var metricsBearerToken = app.Configuration["Metrics:BearerToken"];

        if (!string.IsNullOrWhiteSpace(metricsBearerToken))
        {
            metricsEndpoint.AddEndpointFilter(async (ctx, next) =>
            {
                var authHeader = ctx.HttpContext.Request.Headers.Authorization.ToString();
                if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Results.Unauthorized();
                }

                var providedToken = authHeader["Bearer ".Length..];
                if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(providedToken),
                    System.Text.Encoding.UTF8.GetBytes(metricsBearerToken)))
                {
                    ctx.HttpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Results.Unauthorized();
                }

                return await next(ctx);
            });
        }

        metricsEndpoint.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);

            if (Reeve.Api.Telemetry.PrometheusScrapeGuard.IsEmptyScrape(ctx.HttpContext.Response))
            {
                ctx.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Results.Text(
                    Reeve.Api.Telemetry.PrometheusScrapeGuard.EmptyScrapeBody,
                    "text/plain; charset=utf-8",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return result;
        });
    }

    private static Microsoft.AspNetCore.Mvc.ProblemDetails CreateProblemDetails(HttpContext context, int statusCode, string title, string? detail)
    {
        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Instance = context.Request.Path
        };
        problem.Extensions["traceId"] = context.TraceIdentifier;
        return problem;
    }
}
