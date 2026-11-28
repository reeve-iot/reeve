using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Plugins.Routes;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Routes;

internal sealed record RouteMarker(string Value);

internal sealed class RoutesPlugin(Action<IPluginRouteBuilder> map) : IPluginRoutes
{
    public void MapRoutes(IPluginRouteBuilder routes) => map(routes);
}

internal static class PluginRouteBuilderExtensions
{
    public static void Get(this IPluginRouteBuilder routes, string pattern, string answer, PluginRouteOptions? options = null) =>
        routes.Get(pattern, _ => answer, options);

    public static void Get(
        this IPluginRouteBuilder routes, string pattern, Func<HttpContext, string> answer, PluginRouteOptions? options = null) =>
        routes.Answer(pattern, ["GET"], answer, options);

    public static void Answer(
        this IPluginRouteBuilder routes, string pattern, IReadOnlyCollection<string> methods, Func<HttpContext, string> answer,
        PluginRouteOptions? options = null) =>
        routes.Map(pattern, methods, context => context.Response.WriteAsync(answer(context)), options);

    public static string Route(this HttpContext context, string name) => (string)context.Request.RouteValues[name]!;
}

internal sealed class PluginRouteHost : IAsyncDisposable
{
    public const string HostRoute = "/api/devices";
    public const string HostPermissionRoute = "/api/devices/control";
    public const string GrantedPermission = PermissionCodes.DevicesControl;
    public const string CallerHeader = "X-Test-Caller";
    public const string Anonymous = "anonymous";
    public const string WorkloadToken = WorkloadRestAuthenticationDefaults.TokenType;
    public const string PermissionsHeader = "X-Test-Permissions";
    public const string HoldHeader = "X-Test-Hold";

    private readonly WebApplication _app;

    private PluginRouteHost(WebApplication app, PluginInstanceRoutes routes, HttpClient client, HeldRequest held)
    {
        _app = app;
        Routes = routes;
        Client = client;
        Held = held;
    }

    public HeldRequest Held { get; }

    public PluginInstanceRoutes Routes { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<PluginRouteHost> StartAsync(IReadOnlyList<IPluginRouteConvention>? conventions = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.Services.AddAuthentication(PatAuthenticationDefaults.CookieOrPatSchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestCaller>(PatAuthenticationDefaults.CookieOrPatSchemeName, null);
        builder.Services.AddAuthorization(ReeveAuthorizationPolicies.Add);
        var app = builder.Build();
        var held = new HeldRequest();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey(HoldHeader))
                await held.ParkAsync();
            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<RouteMarker>() is { } marker)
                context.Response.Headers["X-Route-Marker"] = marker.Value;
            await next(context);
        });
        app.MapGet(HostRoute, () => "host");
        app.MapGet(HostPermissionRoute, () => "host controlled").RequireAuthorization(GrantedPermission);
        var source = new PluginInstanceRoutes(app.Services, conventions ?? [], NullLogger<PluginInstanceRoutes>.Instance);
        ((IEndpointRouteBuilder)app).DataSources.Add(source);
        app.MapFallback(() => "spa");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new PluginRouteHost(app, source, new HttpClient { BaseAddress = new Uri(address) }, held);
    }

    public static string Path(Guid instanceId, string relative) => $"/api/plugin/{instanceId:D}/{relative}";

    public static HttpRequestMessage Request(HttpMethod method, string path, string? caller = null, params string[] permissions)
    {
        var request = new HttpRequestMessage(method, path);
        if (caller is not null)
            request.Headers.Add(CallerHeader, caller);
        if (permissions.Length > 0)
            request.Headers.Add(PermissionsHeader, string.Join(',', permissions));
        return request;
    }

    public PluginRouteSet CaptureAndPublish(Guid instanceId, Action<IPluginRouteBuilder> map)
    {
        var set = Routes.Capture(instanceId, new RoutesPlugin(map));
        Routes.Publish(instanceId, set);
        return set;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public sealed class HeldRequest
    {
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Parked => _parked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        public void Release() => _released.TrySetResult();

        public Task ParkAsync()
        {
            _parked.TrySetResult();
            return _released.Task;
        }
    }

    private sealed class TestCaller(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[CallerHeader] == Anonymous)
                return Task.FromResult(AuthenticateResult.NoResult());
            var tokenType = Request.Headers[CallerHeader].ToString() is { Length: > 0 } named ? named : AuthenticationConstants.AccessTokenType;
            var permissions = Request.Headers[PermissionsHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(permission => new Claim(AuthenticationConstants.PermissionsClaim, permission));
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "caller"), new Claim(AuthenticationConstants.TokenTypeClaim, tokenType), .. permissions],
                Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
