using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Api;

public static class WasmEndpointPluginRouting
{
    private static readonly HashSet<string> AllowedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept",
        "Accept-Language",
        "Accept-Encoding",
        "Content-Type",
        "Content-Length",
        "User-Agent",
        "X-Request-Id",
    };

    private static readonly HashSet<string> AllowedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Language",
        "Content-Disposition",
        "Cache-Control",
        "Pragma",
        "Expires",
        "ETag",
        "Last-Modified",
        "Vary",
        "Age",
        "Retry-After",
    };

    internal const string EndpointContentSecurityPolicy = "sandbox";
    private static readonly string[] AllRoutedMethods = new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    internal static Dictionary<string, string> BuildForwardedHeaders(IHeaderDictionary requestHeaders)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in requestHeaders)
        {
            if (AllowedRequestHeaders.Contains(header.Key))
            {
                headers[header.Key] = header.Value.ToString();
            }
        }

        return headers;
    }

    public static IEndpointRouteBuilder MapWasmEndpointPlugins(this IEndpointRouteBuilder routes)
    {
        routes.MapMethods(
            "api/plugins/{pluginTypeId}/{**rest}",
            AllRoutedMethods,
            HandleAsync)
            .AcknowledgeWrites()
            .RequireAuthorization(AuthorizationPolicies.IntegrationsManage);

        return routes;
    }

    internal static async Task<IResult> HandleAsync(
        string pluginTypeId,
        string? rest,
        HttpContext httpContext,
        IPluginInstanceManager instanceManager,
        IPoolHostRefusals poolHostRefusals,
        CancellationToken cancellationToken)
    {
        var plugin = instanceManager.GetRunningEndpointPlugin(pluginTypeId);
        if (plugin is null)
        {
            return await Missing(pluginTypeId, instanceManager, poolHostRefusals, cancellationToken).ConfigureAwait(false);
        }

        var headers = BuildForwardedHeaders(httpContext.Request.Headers);

        string? body = null;
        if (httpContext.Request.ContentLength is > 0 || httpContext.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            using var reader = new StreamReader(httpContext.Request.Body);
            body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        var query = httpContext.Request.QueryString.HasValue
            ? httpContext.Request.QueryString.Value.TrimStart('?')
            : null;

        var request = new HttpEndpointRequest(
            httpContext.Request.Method,
            rest ?? string.Empty,
            string.IsNullOrEmpty(query) ? null : query,
            headers,
            body);

        HttpEndpointResponse response;
        try
        {
            response = await plugin.HandleRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (PoolForwardCodes.RanNothing(exception.Code))
        {
            return ForwardRefused(exception);
        }
        catch
        {
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        return new EndpointPluginResult(response);
    }

    private static async Task<IResult> Missing(
        string pluginTypeId, IPluginInstanceManager instanceManager, IPoolHostRefusals poolHostRefusals, CancellationToken cancellationToken)
    {
        if (instanceManager.HasRemoteInstanceOf(pluginTypeId))
        {
            return Results.NotFound();
        }

        return await poolHostRefusals.ForTypeAsync(pluginTypeId, cancellationToken).ConfigureAwait(false) is { } refusal
            ? NotPoolHost(refusal)
            : Results.NotFound();
    }

    private static IResult ForwardRefused(PooledPluginCallException exception)
    {
        var status = string.Equals(exception.Code, PoolForwardCodes.TooLarge, StringComparison.Ordinal)
            ? StatusCodes.Status413PayloadTooLarge
            : StatusCodes.Status503ServiceUnavailable;
        var problem = new ProblemDetails { Status = status, Detail = exception.Message };
        problem.Extensions["errorCode"] = exception.Code;
        return Results.Json(problem, statusCode: status, contentType: "application/problem+json");
    }

    private static IResult NotPoolHost(PoolHostRefusal refusal)
    {
        var problem = new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Detail = refusal.Message };
        problem.Extensions["errorCode"] = PoolHostRefusal.Code;
        return Results.Json(problem, statusCode: StatusCodes.Status503ServiceUnavailable, contentType: "application/problem+json");
    }

    internal sealed class EndpointPluginResult(HttpEndpointResponse response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = response.Status is > 0 ? response.Status : 200;

            if (response.Headers is { Count: > 0 })
            {
                foreach (var (key, value) in response.Headers)
                {
                    if (!AllowedResponseHeaders.Contains(key))
                    {
                        continue;
                    }

                    httpContext.Response.Headers[key] = value;
                }
            }

            httpContext.Response.Headers.XContentTypeOptions = "nosniff";
            httpContext.Response.Headers.Append("Content-Security-Policy", EndpointContentSecurityPolicy);

            if (!string.IsNullOrEmpty(response.Body))
            {
                await httpContext.Response.WriteAsync(response.Body, httpContext.RequestAborted).ConfigureAwait(false);
            }
        }
    }
}
