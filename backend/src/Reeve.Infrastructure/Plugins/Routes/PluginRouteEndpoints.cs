using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Routes;

internal sealed record PluginRouteDiagnostics(string Route) : IRouteDiagnosticsMetadata;

internal sealed record PluginRouteDescription(
    string? Pattern, IReadOnlyList<string>? HttpMethods, RequestDelegate? Handler, bool AllowAnonymous, string? RequiredPermission);

internal sealed class PluginRouteCapture : IPluginRouteBuilder
{
    private readonly List<PluginRouteDescription> _routes = [];
    private bool _closed;

    public void Map(string pattern, IReadOnlyCollection<string> httpMethods, RequestDelegate handler, PluginRouteOptions? options = null)
    {
        var route = new PluginRouteDescription(
            pattern, httpMethods?.ToArray(), handler, options?.AllowAnonymous ?? false, options?.RequiredPermission);
        lock (_routes)
        {
            if (_closed)
                throw new InvalidOperationException("A plugin route was mapped after MapRoutes returned; the host takes routes only while MapRoutes runs.");
            _routes.Add(route);
        }
    }

    public IReadOnlyList<PluginRouteDescription> Close()
    {
        lock (_routes)
        {
            _closed = true;
            return _routes.ToArray();
        }
    }
}

internal sealed class PluginRouteEndpoints
{
    private const string TokenSeparators = "\"(),/:;<=>?@[\\]{}";

    private static readonly MethodInfo HandlerMethod = typeof(RequestDelegate).GetMethod(nameof(RequestDelegate.Invoke))!;

    private readonly IServiceProvider _services;
    private readonly IReadOnlyList<Action<EndpointBuilder>> _conventions;

    public PluginRouteEndpoints(IServiceProvider services, IEnumerable<IPluginRouteConvention> conventions)
    {
        _services = services;
        var collected = new CollectedConventions();
        foreach (var convention in conventions)
            convention.Apply(collected);
        _conventions = [.. collected.Conventions, .. collected.FinallyConventions];
    }

    public const string RouteTemplatePrefix = "api/plugin/{instanceId}";

    public static RoutePattern PrefixOf(Guid instanceId) => RoutePatternFactory.Parse($"api/plugin/{instanceId:D}");

    public static string RouteTemplate(string relative) => relative.Length == 0 ? RouteTemplatePrefix : $"{RouteTemplatePrefix}/{relative}";

    public string? Build(Guid instanceId, PluginRouteDescription route, PluginRouteLease lease, int index, out RouteEndpoint endpoint)
    {
        endpoint = null!;
        if (route.Handler is null)
            return "has no handler";
        if (MethodRefusal(route.HttpMethods) is { } methods)
            return methods;
        if (AccessRefusal(route) is { } access)
            return access;
        if (PatternRefusal(instanceId, route.Pattern, out var pattern) is { } refusal)
            return refusal;

        var builder = new RouteEndpointBuilder(null, pattern, 0) { ApplicationServices = _services };
        builder.Metadata.Add(new HttpMethodMetadata(route.HttpMethods!));
        builder.Metadata.Add(route.AllowAnonymous
            ? new AllowAnonymousAttribute()
            : new AuthorizeAttribute(route.RequiredPermission ?? AuthorizationPolicies.AccessToken));
        builder.Metadata.Add(new ExcludeFromDescriptionAttribute());
        builder.Metadata.Add(new PluginRouteDiagnostics(RouteTemplate(route.Pattern!)));
        foreach (var convention in _conventions)
            convention(builder);

        endpoint = new RouteEndpoint(
            Compose(context => lease.Handler(index) is { } handler ? Guarded(handler, context) : Vacated(lease, context), builder.FilterFactories),
            pattern,
            0,
            new EndpointMetadataCollection(builder.Metadata),
            $"Plugin instance {instanceId:D}: {string.Join(',', route.HttpMethods!)} {pattern.RawText}");
        return null;
    }

    private static string? MethodRefusal(IReadOnlyList<string>? methods)
    {
        if (methods is null || methods.Count == 0)
            return "answers no HTTP method";
        foreach (var method in methods)
        {
            if (string.IsNullOrEmpty(method) || !method.All(c => c is > ' ' and <= '~' && !TokenSeparators.Contains(c)))
                return $"has the HTTP method '{method}', which is not an HTTP token";
        }

        return null;
    }

    private string? AccessRefusal(PluginRouteDescription route)
    {
        if (route.RequiredPermission is not { } permission)
            return null;
        if (route.AllowAnonymous)
            return "both allows anonymous callers and requires a permission";
        if (!PermissionCodes.All.Contains(permission)
            || _services.GetRequiredService<IOptions<AuthorizationOptions>>().Value.GetPolicy(permission) is null)
            return $"requires the permission '{permission}', which the host has no authorization policy for";
        return null;
    }

    private string? PatternRefusal(Guid instanceId, string? relative, out RoutePattern pattern)
    {
        pattern = null!;
        if (relative is null)
            return "has no pattern";
        if (relative.StartsWith('/') || relative.StartsWith("~/", StringComparison.Ordinal))
            return $"'{relative}' is rooted, and a plugin route is relative to its instance prefix";

        RoutePattern parsed;
        try
        {
            parsed = RoutePatternFactory.Parse(relative);
        }
        catch (RoutePatternException ex)
        {
            return $"'{relative}' is not a route pattern ({ex.Message})";
        }

        if (parsed.PathSegments.Any(segment => segment.Parts is [RoutePatternLiteralPart { Content: "." or ".." }]))
            return $"'{relative}' has a dot segment, which no request path keeps";

        var prefix = PrefixOf(instanceId);
        pattern = RoutePatternFactory.Pattern(
            relative.Length == 0 ? prefix.RawText : $"{prefix.RawText}/{relative}",
            prefix.PathSegments.Concat(parsed.PathSegments));

        var policies = _services.GetRequiredService<ParameterPolicyFactory>();
        foreach (var parameter in pattern.Parameters)
        {
            foreach (var reference in parameter.ParameterPolicies)
            {
                try
                {
                    policies.Create(parameter, reference);
                }
                catch (Exception ex)
                {
                    return $"'{relative}' has the constraint '{reference.Content}', which the host cannot resolve ({ex.GetType().Name})";
                }
            }
        }

        return null;
    }

    private static Task Guarded(RequestDelegate handler, HttpContext context) =>
        handler(PluginRequestServices.ContextFor(context));

    private static Task Vacated(PluginRouteLease lease, HttpContext context)
    {
        context.Response.StatusCode = lease.VacatedStatus;
        return Task.CompletedTask;
    }

    private RequestDelegate Compose(
        RequestDelegate handler, IList<Func<EndpointFilterFactoryContext, EndpointFilterDelegate, EndpointFilterDelegate>> filters)
    {
        if (filters.Count == 0)
            return handler;

        EndpointFilterDelegate pipeline = async invocation =>
        {
            var response = invocation.HttpContext.Response;
            var written = await WriteTrackingResponseBody.RunAsync(handler, invocation.HttpContext).ConfigureAwait(false);
            return written || response.HasStarted ? EmptyHttpResult.Instance : new UnwrittenResponse(response.StatusCode);
        };
        var context = new EndpointFilterFactoryContext { MethodInfo = HandlerMethod, ApplicationServices = _services };
        for (var index = filters.Count - 1; index >= 0; index--)
            pipeline = filters[index](context, pipeline);

        return async http =>
        {
            if (await pipeline(new DefaultEndpointFilterInvocationContext(http)).ConfigureAwait(false) is IResult result)
                await result.ExecuteAsync(http).ConfigureAwait(false);
        };
    }

    private sealed class UnwrittenResponse(int statusCode) : IResult, IStatusCodeHttpResult
    {
        public int? StatusCode => statusCode;

        public Task ExecuteAsync(HttpContext httpContext) => Task.CompletedTask;
    }

    private sealed class CollectedConventions : IEndpointConventionBuilder
    {
        public List<Action<EndpointBuilder>> Conventions { get; } = [];

        public void Add(Action<EndpointBuilder> convention) => Conventions.Add(convention);

        public List<Action<EndpointBuilder>> FinallyConventions { get; } = [];

        public void Finally(Action<EndpointBuilder> finallyConvention) => FinallyConventions.Add(finallyConvention);
    }
}
