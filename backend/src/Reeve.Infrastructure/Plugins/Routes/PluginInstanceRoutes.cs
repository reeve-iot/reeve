using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Routes;

public sealed class PluginInstanceRoutes : EndpointDataSource
{
    private const int InstanceFallbackOrder = int.MaxValue - 1;
    private const int AbsentInstanceOrder = int.MaxValue;

    [ThreadStatic]
    private static List<Action>? deferredSignals;

    private readonly PluginRouteEndpoints _endpointFactory;
    private readonly ILogger<PluginInstanceRoutes> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Published> _instances = new();
    private readonly RouteEndpoint _absentInstance;
    private IReadOnlyList<Endpoint> _endpoints;
    private CancellationTokenSource _changed = new();

    public PluginInstanceRoutes(
        IServiceProvider services, IEnumerable<IPluginRouteConvention> conventions, ILogger<PluginInstanceRoutes> logger)
    {
        _endpointFactory = new PluginRouteEndpoints(services, conventions);
        _logger = logger;
        _absentInstance = Fallback(
            RoutePatternFactory.Parse("api/plugin/{**rest}"), "api/plugin/{**rest}", AbsentInstanceOrder, NotFound, "Plugin instance not present");
        _endpoints = [_absentInstance];
    }

    public override IReadOnlyList<Endpoint> Endpoints => Volatile.Read(ref _endpoints);

    public override IChangeToken GetChangeToken()
    {
        lock (_gate)
            return new CancellationChangeToken(_changed.Token);
    }

    public static SignalScope DeferSignals()
    {
        if (deferredSignals is not null)
            return default;
        deferredSignals = [];
        return new SignalScope(owner: true);
    }

    public PluginRouteSet Capture(Guid instanceId, object plugin)
    {
        if (plugin is not IPluginRoutes routes)
            return PluginRouteSet.None;

        var capture = new PluginRouteCapture();
        try
        {
            routes.MapRoutes(capture);
        }
        catch (Exception ex)
        {
            capture.Close();
            return Refuse(instanceId, $"mapping its routes threw {ex.GetType().Name}: {ex.Message}");
        }

        var described = capture.Close();
        var lease = new PluginRouteLease([.. described.Select(route => route.Handler!)]);
        var endpoints = new RouteEndpoint[described.Count];
        for (var index = 0; index < described.Count; index++)
        {
            if (_endpointFactory.Build(instanceId, described[index], lease, index, out endpoints[index]) is { } refusal)
                return Refuse(instanceId, $"route '{described[index].Pattern}' {refusal}");
        }

        return PluginRouteSet.Accepted(endpoints, lease);
    }

    public void Publish(Guid instanceId, PluginRouteSet set)
    {
        Change(() =>
        {
            if (set == PluginRouteSet.None && !_instances.ContainsKey(instanceId))
                return false;
            Vacate(instanceId, StatusCodes.Status503ServiceUnavailable);
            _instances[instanceId] = new Published(
                [.. set.Endpoints, InstanceFallback(instanceId, NotFound, "Plugin route not mapped")], set.Lease);
            return true;
        });
    }

    public void Suspend(Guid instanceId)
    {
        Change(() =>
        {
            if (!_instances.TryGetValue(instanceId, out var published))
                return false;
            published.Lease?.Vacate(StatusCodes.Status503ServiceUnavailable);
            _instances[instanceId] = published with { Endpoints = [InstanceFallback(instanceId, Unavailable, "Plugin instance not running")] };
            return true;
        });
    }

    public void Forget(Guid instanceId) => Change(() =>
    {
        Vacate(instanceId, StatusCodes.Status404NotFound);
        return _instances.Remove(instanceId);
    });

    private void Vacate(Guid instanceId, int status)
    {
        if (_instances.TryGetValue(instanceId, out var published))
            published.Lease?.Vacate(status);
    }

    private PluginRouteSet Refuse(Guid instanceId, string refusal)
    {
        _logger.LogError(
            "The routes of plugin instance {InstanceId} were refused, so none of them are served: {Reason}",
            instanceId, refusal);
        return PluginRouteSet.Refused(refusal);
    }

    private void Change(Func<bool> apply)
    {
        CancellationTokenSource replaced;
        lock (_gate)
        {
            if (!apply())
                return;
            Volatile.Write(ref _endpoints, [.. _instances.Values.SelectMany(published => published.Endpoints), _absentInstance]);
            replaced = _changed;
            _changed = new CancellationTokenSource();
        }

        if (deferredSignals is { } deferred)
            deferred.Add(() => Signal(replaced));
        else
            Signal(replaced);
    }

    private void Signal(CancellationTokenSource replaced)
    {
        try
        {
            replaced.Cancel();
        }
        catch (AggregateException ex)
        {
            _logger.LogError(ex, "Rebuilding the routes after a plugin route change failed.");
        }
        finally
        {
            replaced.Dispose();
        }
    }

    private static RouteEndpoint InstanceFallback(Guid instanceId, RequestDelegate answer, string displayName) =>
        Fallback(
            RoutePatternFactory.Parse($"api/plugin/{instanceId:D}/{{**rest}}"), PluginRouteEndpoints.RouteTemplate("{**rest}"),
            InstanceFallbackOrder, answer, displayName);

    private static RouteEndpoint Fallback(RoutePattern pattern, string template, int order, RequestDelegate answer, string displayName) =>
        new(answer, pattern, order,
            new EndpointMetadataCollection(new ExcludeFromDescriptionAttribute(), new PluginRouteDiagnostics(template)),
            $"{displayName} {pattern.RawText}");

    private static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    private static Task Unavailable(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return Task.CompletedTask;
    }

    private sealed record Published(IReadOnlyList<Endpoint> Endpoints, PluginRouteLease? Lease);

    public readonly struct SignalScope(bool owner) : IDisposable
    {
        public void Dispose()
        {
            if (!owner || deferredSignals is not { } deferred)
                return;
            deferredSignals = null;
            foreach (var signal in deferred)
                signal();
        }
    }
}
