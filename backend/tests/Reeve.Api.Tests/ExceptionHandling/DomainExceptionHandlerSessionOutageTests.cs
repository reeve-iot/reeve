using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.Tests.ExceptionHandling;

public sealed class DomainExceptionHandlerSessionOutageTests
{
    [Fact]
    public async Task A_session_the_database_cannot_be_asked_about_is_answered_503_and_not_401()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_ => new DiagnosticListener("session-outage"));
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql("Host=127.0.0.1;Port=1;Timeout=5;Pooling=false"));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<SessionTokenProtector>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<IClusterBus>());
        services.AddSingleton(Substitute.For<IHubCredentialRevocationNotifier>());
        services.AddSingleton(Substitute.For<IConfigView<AccessState>>());
        services.AddSingleton(Substitute.For<IUserGrantSource>());
        services.AddSingleton(Substitute.For<IOidcSessionRefresh>());
        services.AddSingleton<ISessionStore, PostgresSessionStore>();
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddProblemDetails();
        services.AddAuthentication(SessionCookieDefaults.SchemeName)
            .AddScheme<SessionCookieAuthenticationOptions, SessionCookieAuthenticationHandler>(SessionCookieDefaults.SchemeName, null);
        await using var provider = services.BuildServiceProvider();

        var app = new ApplicationBuilder(provider);
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.Run(context => context.ChallengeAsync());
        await using var scope = provider.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, Response = { Body = new MemoryStream() } };
        context.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}=some-session";

        await app.Build()(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("5");
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        body.RootElement.GetProperty("errorCode").GetString().Should().Be("database_unavailable");
    }
}
