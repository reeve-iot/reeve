using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Controllers;
using Reeve.Contracts;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.Tests.Controllers;

public sealed class OwnerSelfServicePolicyTests
{
    public static TheoryData<string, Claim[], bool> Callers => new()
    {
        { "a session", [], true },
        { "a token with no scope", Token(null), true },
        { "a token scoped to everything", Token(PatScopeJson.Serialize(PatScope.FullAccess)), true },
        { "a token scoped to named permissions", Token(PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit([PermissionCodes.LocationsView, PermissionCodes.DevicesView]), new PatDeviceFilter()))), false },
        { "a token with every permission but one device", Token(PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Wildcard, new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [Guid.NewGuid()] }))), false },
        { "a token with a malformed scope", Token("{not json"), false },
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task Only_a_caller_that_stands_in_for_its_owner_reaches_the_owners_own_data(string caller, Claim[] extraClaims, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(ReeveAuthorizationPolicies.Add);
        var authorization = services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(AuthenticationConstants.PermissionsClaim, PermissionCodes.LocationsView),
            .. extraClaims,
        ];

        var result = await authorization.AuthorizeAsync(
            new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), ReeveAuthorizationPolicies.OwnerSelfService);

        result.Succeeded.Should().Be(allowed, caller);
    }

    public static TheoryData<Type, string, bool> Endpoints => new()
    {
        { typeof(LocationsController), nameof(LocationsController.UpdateMyLocation), true },
        { typeof(LocationsController), nameof(LocationsController.GetMyLatestLocation), true },
        { typeof(LocationsController), nameof(LocationsController.GetMyHistory), true },
        { typeof(LocationsController), nameof(LocationsController.GetMyLatestDeviceLocations), true },
        { typeof(LocationsController), nameof(LocationsController.GetLatestUserLocations), false },
        { typeof(PushDevicesController), nameof(PushDevicesController.RegisterDevice), true },
        { typeof(PushDevicesController), nameof(PushDevicesController.UnregisterDevice), true },
        { typeof(PushDevicesController), nameof(PushDevicesController.GetDevices), true },
        { typeof(UserPreferencesController), nameof(UserPreferencesController.Get), true },
        { typeof(UserPreferencesController), nameof(UserPreferencesController.Put), true },
        { typeof(UserPreferencesController), nameof(UserPreferencesController.AddFavorite), true },
        { typeof(UserPreferencesController), nameof(UserPreferencesController.RemoveFavorite), true },
        { typeof(DashboardsController), nameof(DashboardsController.GetTabConfig), true },
        { typeof(DashboardsController), nameof(DashboardsController.UpdateTabConfig), true },
        { typeof(DashboardsController), nameof(DashboardsController.UnpinSharedDashboard), true },
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task An_own_data_endpoint_refuses_a_token_narrower_than_its_owner_and_admits_a_session(Type controller, string action, bool ownData)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(ReeveAuthorizationPolicies.Add);
        using var provider = services.BuildServiceProvider();
        var policy = await AuthorizationPolicy.CombineAsync(
            provider.GetRequiredService<IAuthorizationPolicyProvider>(),
            controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(controller.GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>(inherit: true)));
        var authorization = provider.GetRequiredService<IAuthorizationService>();
        var narrowToken = Principal(Token(PatScopeJson.Serialize(new PatScope(
            PatPermissionFilter.Explicit([PermissionCodes.LocationsView, PermissionCodes.DevicesView]), new PatDeviceFilter()))));

        var session = await authorization.AuthorizeAsync(Principal([]), null, policy!);
        var token = await authorization.AuthorizeAsync(narrowToken, null, policy!);

        session.Succeeded.Should().BeTrue();
        token.Succeeded.Should().Be(!ownData);
    }

    public static TheoryData<string, bool> SignOutEndpoints => new()
    {
        { nameof(AuthController.Logout), true },
        { nameof(AuthController.LogoutAll), true },
        { nameof(AuthController.Me), false },
    };

    [Theory]
    [MemberData(nameof(SignOutEndpoints))]
    public void Signing_out_takes_the_session_cookie_and_refuses_a_bearer_token(string action, bool cookieOnly)
    {
        var method = typeof(AuthController).GetMethod(action)!;
        var filters = typeof(AuthController).GetCustomAttributes(inherit: true)
            .Concat(method.GetCustomAttributes(inherit: true))
            .OfType<IResourceFilter>()
            .ToArray();

        var bearer = RunResourceFilters(filters, "Bearer rv_pat_token");
        var cookie = RunResourceFilters(filters, null);

        cookie.Should().BeNull();
        if (cookieOnly)
        {
            bearer.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            method.GetCustomAttributes<AuthorizeAttribute>().Should().ContainSingle()
                .Which.AuthenticationSchemes.Should().Be(SessionCookieDefaults.SchemeName);
        }
        else
        {
            bearer.Should().BeNull();
        }
    }

    private static IActionResult? RunResourceFilters(IResourceFilter[] filters, string? authorization)
    {
        var http = new DefaultHttpContext();
        if (authorization is not null)
        {
            http.Request.Headers.Authorization = authorization;
        }

        var context = new ResourceExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>(),
            new List<IValueProviderFactory>());
        foreach (var filter in filters)
        {
            filter.OnResourceExecuting(context);
        }

        return context.Result;
    }

    private static ClaimsPrincipal Principal(Claim[] extraClaims) =>
        new(new ClaimsIdentity(
        [
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
            new(AuthenticationConstants.PermissionsClaim, PermissionCodes.LocationsView),
            .. extraClaims,
        ], "test"));

    private static Claim[] Token(string? scopeJson) =>
        scopeJson is null
            ? [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString())]
            : [new(PatScopeClaims.TokenIdClaim, Guid.NewGuid().ToString()), new(PatScopeClaims.ScopeJsonClaim, scopeJson)];
}
