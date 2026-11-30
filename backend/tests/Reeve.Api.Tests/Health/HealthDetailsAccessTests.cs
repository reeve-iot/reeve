using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Tests.Health;

public sealed class HealthDetailsAccessTests
{
    private const string PermissionsHeader = "X-Test-Permissions";
    private const string BrokenHeader = "X-Test-Broken";

    private static ServiceProvider Provider(bool registerPolicy = true, ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            if (logs is not null)
            {
                builder.AddProvider(logs);
            }
        });
        services.AddAuthentication("Anonymous")
            .AddScheme<AuthenticationSchemeOptions, SilentHandler>("Anonymous", _ => { })
            .AddScheme<AuthenticationSchemeOptions, HeaderHandler>(PatAuthenticationDefaults.CookieOrPatSchemeName, _ => { });
        services.AddAuthorization(options =>
        {
            if (registerPolicy)
            {
                options.AddPolicy(PermissionCodes.HomeManage, policy =>
                {
                    policy.AuthenticationSchemes = [PatAuthenticationDefaults.CookieOrPatSchemeName];
                    policy.RequireAuthenticatedUser();
                    policy.RequireClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.HomeManage);
                });
            }
        });
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext Context(ServiceProvider provider, params (string Name, string Value)[] headers)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        return context;
    }

    [Fact]
    public async Task Caller_with_no_credentials_may_not_view_detail()
    {
        await using var provider = Provider();

        (await HealthDetailsAccess.MayViewDetailAsync(Context(provider))).Should().BeFalse();
    }

    [Fact]
    public async Task Authenticated_caller_holding_the_permission_may_view_detail()
    {
        await using var provider = Provider();
        var context = Context(provider, ("Authorization", "Bearer token"), (PermissionsHeader, PermissionCodes.HomeManage));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeTrue();
    }

    [Fact]
    public async Task A_session_cookie_alone_is_enough_to_view_detail()
    {
        await using var provider = Provider();
        var context = Context(provider, ("Cookie", $"{SessionCookieDefaults.CookieName}={PermissionCodes.HomeManage}"));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeTrue();
    }

    [Fact]
    public async Task A_missing_policy_fails_closed_and_says_so()
    {
        var logs = new CapturingLogs();
        await using var provider = Provider(registerPolicy: false, logs);
        var context = Context(provider, ("Authorization", "Bearer token"), (PermissionsHeader, PermissionCodes.HomeManage));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeFalse();
        logs.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Authenticated_caller_without_the_permission_may_not_view_detail()
    {
        await using var provider = Provider();
        var context = Context(provider, ("Authorization", "Bearer token"), (PermissionsHeader, PermissionCodes.DevicesView));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeFalse();
    }

    [Fact]
    public async Task Credentials_that_fail_authentication_do_not_grant_detail()
    {
        await using var provider = Provider();
        var context = Context(provider, ("Authorization", "Bearer nonsense"));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeFalse();
    }

    [Fact]
    public async Task An_authentication_failure_degrades_to_the_reduced_answer_instead_of_failing_the_probe()
    {
        var logs = new CapturingLogs();
        await using var provider = Provider(logs: logs);
        var context = Context(provider, ("Authorization", "Bearer token"), (BrokenHeader, "1"));

        (await HealthDetailsAccess.MayViewDetailAsync(context)).Should().BeFalse();
        logs.Warnings.Should().ContainSingle().Which.Should().Contain(nameof(InvalidOperationException));
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Capture(Warnings);

        public void Dispose()
        {
        }

        private sealed class Capture(List<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    warnings.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class SilentHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    private sealed class HeaderHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.ContainsKey(BrokenHeader))
            {
                throw new InvalidOperationException("the credential store is down");
            }

            var permissions = Request.Headers[PermissionsHeader].ToString();
            if (permissions.Length == 0)
            {
                Request.Cookies.TryGetValue(SessionCookieDefaults.CookieName, out permissions);
            }

            if (string.IsNullOrEmpty(permissions))
            {
                return Task.FromResult(AuthenticateResult.Fail("no recognised credential"));
            }

            var claims = new List<Claim>
            {
                new(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType),
                new(AuthenticationConstants.PermissionsClaim, permissions),
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
