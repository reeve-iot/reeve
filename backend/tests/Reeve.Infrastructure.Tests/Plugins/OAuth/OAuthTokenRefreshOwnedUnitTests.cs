using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using System.Net;
using System.Net.Http;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthTokenRefreshOwnedUnitTests : IDisposable
{
    private const string Kind = OAuthTokenRefreshOwnedUnit.Key;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly ServiceProvider provider;
    private readonly DbContextOptions<ReeveDbContext> dbOptions;
    private readonly FakeTimeProvider time = new();
    private readonly HeldUnitKinds held = new();
    private readonly ErrorCountingLogger<OAuthTokenRefreshOwnedUnit> logger = new();
    private readonly IDataProtector protector;
    private int requests;

    public OAuthTokenRefreshOwnedUnitTests()
    {
        dbOptions = new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddSingleton(dbOptions);
        services.AddScoped(sp => new ReeveDbContext(sp.GetRequiredService<DbContextOptions<ReeveDbContext>>()));
        services.AddDataProtection();
        services.AddSingleton(sp => new PluginOAuthClientTokenStore(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IDataProtectionProvider>(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        provider = services.BuildServiceProvider();
        protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
    }

    public void Dispose() => provider.Dispose();

    private OAuthTokenRefreshOwnedUnit Unit()
    {
        var handler = new CountingHandler(() => Interlocked.Increment(ref requests));
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(OAuthClientTokenRefreshRunner.RefreshClientName).Returns(_ => new HttpClient(handler));
        var runner = new OAuthClientTokenRefreshRunner(
            provider.GetRequiredService<IServiceScopeFactory>(),
            http,
            Options.Create(new PluginOAuthOptions { RefreshAheadSeconds = 300, MaxTransientRefreshFailures = 3, MinSecondsBetweenRefreshAttempts = 0 }),
            new SafeModeState(false, null),
            new OAuthReauthAlert(Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(), Substitute.For<IServiceScopeFactory>(), Substitute.For<ILogger<OAuthReauthAlert>>()),
            new Reeve.Infrastructure.Tests.Plugins.OAuth.FakeRemoteOAuthContexts(),
            Substitute.For<ILogger<OAuthClientTokenRefreshRunner>>());
        return new OAuthTokenRefreshOwnedUnit(runner, held, time, logger);
    }

    private async Task SeedDueTokenAsync()
    {
        await using var db = new ReeveDbContext(dbOptions);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "spotify", "spotify", true, DateTimeOffset.UtcNow));
        db.OAuthClientTokens.Add(new OAuthClientTokenRecord(
            instanceId, protector.Protect("access"), protector.Protect("refresh"), DateTimeOffset.UtcNow.AddMinutes(4), "scope", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Register(instanceId, new OAuthRefreshContext("https://provider.example.com/token", "client", "secret"));
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        try { await Spin.UntilAsync(condition, Limit); }
        catch (TimeoutException) { }
        condition().Should().BeTrue("the condition was expected to hold within 30 seconds");
    }

    [Fact]
    public async Task The_loop_refreshes_on_each_interval_while_owned_and_stops_with_the_tenure()
    {
        await SeedDueTokenAsync();
        var unit = Unit();
        var context = new TestOwnedContext(Kind);
        using var stop = new CancellationTokenSource();

        var run = unit.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => Volatile.Read(ref requests) == 1);
        held.Snapshot().Should().Equal(Kind);

        time.Advance(OAuthTokenRefreshOwnedUnit.Interval);
        await UntilAsync(() => Volatile.Read(ref requests) == 2);

        await stop.CancelAsync();
        await unit.OnLostAsync(context);
        await run.WaitAsync(Limit);
        held.Snapshot().Should().BeEmpty();

        time.Advance(OAuthTokenRefreshOwnedUnit.Interval * 3);
        Volatile.Read(ref requests).Should().Be(2, "no tick starts once the tenure was lost");
    }

    [Fact]
    public async Task A_tenure_that_has_ended_sends_no_request_and_ends_the_loop_quietly()
    {
        await SeedDueTokenAsync();
        var unit = Unit();
        var context = new TestOwnedContext(Kind);
        context.Revoke();
        using var stop = new CancellationTokenSource();

        var run = unit.OnAcquiredAsync(context, stop.Token);
        await run.WaitAsync(Limit);

        Volatile.Read(ref requests).Should().Be(0);
        logger.Errors.Should().Be(0, "a refused check is the tenure ending, not a failed tick");
        time.Advance(OAuthTokenRefreshOwnedUnit.Interval * 3);
        Volatile.Read(ref requests).Should().Be(0, "the loop is over");
    }

    [Fact]
    public async Task A_loss_that_overtook_the_acquire_starts_nothing_and_holds_nothing()
    {
        await SeedDueTokenAsync();
        var unit = Unit();
        var context = new TestOwnedContext(Kind);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        await unit.OnLostAsync(context);
        await unit.OnAcquiredAsync(context, stop.Token).WaitAsync(Limit);

        Volatile.Read(ref requests).Should().Be(0);
        held.Snapshot().Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_tenure_runs_after_the_first_was_lost()
    {
        await SeedDueTokenAsync();
        var unit = Unit();
        var context = new TestOwnedContext(Kind);
        using var first = new CancellationTokenSource();
        var firstRun = unit.OnAcquiredAsync(context, first.Token);
        await UntilAsync(() => Volatile.Read(ref requests) == 1);
        await first.CancelAsync();
        await unit.OnLostAsync(context);
        await firstRun.WaitAsync(Limit);

        using var second = new CancellationTokenSource();
        var secondRun = unit.OnAcquiredAsync(context, second.Token);
        await UntilAsync(() => Volatile.Read(ref requests) == 2);
        held.Snapshot().Should().Equal(Kind);

        await second.CancelAsync();
        await unit.OnLostAsync(context);
        await secondRun.WaitAsync(Limit);
    }

    private sealed class CountingHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{\"error\":\"server_error\"}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ErrorCountingLogger<T> : ILogger<T>
    {
        private int errors;

        public int Errors => Volatile.Read(ref errors);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Interlocked.Increment(ref errors);
            }
        }
    }
}
