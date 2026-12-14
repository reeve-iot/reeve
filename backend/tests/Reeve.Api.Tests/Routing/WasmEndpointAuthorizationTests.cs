using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.Tests.Routing;

public sealed class WasmEndpointAuthorizationTests : IAsyncLifetime
{
    private const string EndpointPath = "/api/plugins/acme.endpoint/ping";
    private const string CallerHeader = "X-Test-Caller";
    private const string ReachedRoute = "reached api/plugins/{pluginTypeId}/{**rest}";

    private readonly ConcurrentDictionary<string, ClaimsPrincipal> _callers = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        builder.Services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>(Reeve.Tests.Shared.FixedPoolHostRefusals.Never());
        builder.Services.AddSingleton<IReadOnlyDictionary<string, ClaimsPrincipal>>(_callers);
        builder.Services
            .AddAuthentication(PatAuthenticationDefaults.CookieOrPatSchemeName)
            .AddScheme<AuthenticationSchemeOptions, NamedCallerHandler>(PatAuthenticationDefaults.CookieOrPatSchemeName, _ => { });
        builder.Services.AddAuthorization(ReeveAuthorizationPolicies.Add);
        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.Use((HttpContext context, RequestDelegate _) =>
            context.Response.WriteAsync("reached " + (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText));
        _app.MapWasmEndpointPlugins();
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task A_session_without_integration_management_is_refused_and_one_with_it_gets_through()
    {
        var guest = await SendAsync(Session(PermissionCodes.DevicesView, PermissionCodes.DevicesControl));

        var manager = await SendAsync(Session(PermissionCodes.IntegrationsManage));

        guest.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        manager.StatusCode.Should().Be(HttpStatusCode.OK);
        (await manager.Content.ReadAsStringAsync()).Should().Be(ReachedRoute);
    }

    [Fact]
    public async Task An_anonymous_caller_is_challenged()
    {
        var anonymous = await _client.GetAsync(EndpointPath);

        var manager = await SendAsync(Session(PermissionCodes.IntegrationsManage));

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        manager.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private Task<HttpResponseMessage> SendAsync(ClaimsPrincipal caller)
    {
        var key = Guid.NewGuid().ToString("N");
        _callers[key] = caller;
        var request = new HttpRequestMessage(HttpMethod.Get, EndpointPath);
        request.Headers.Add(CallerHeader, key);
        return _client.SendAsync(request);
    }

    private static ClaimsPrincipal Session(params string[] permissions) => Principal(permissions, []);

    private static ClaimsPrincipal Principal(IEnumerable<string> permissions, Claim[] extraClaims) =>
        new(new ClaimsIdentity(
        [
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            .. permissions.Select(code => new Claim(AuthenticationConstants.PermissionsClaim, code)),
            .. extraClaims,
        ], "test"));

    private sealed class NamedCallerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory loggerFactory,
        UrlEncoder encoder,
        IReadOnlyDictionary<string, ClaimsPrincipal> callers) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(
                Request.Headers.TryGetValue(CallerHeader, out var key) && callers.TryGetValue(key.ToString(), out var caller)
                    ? AuthenticateResult.Success(new AuthenticationTicket(caller, Scheme.Name))
                    : AuthenticateResult.NoResult());
    }
}
