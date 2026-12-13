using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using System.Net;
using System.Net.Http;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthTokenRefreshHostedServiceTests : IDisposable
{
    private const string TestClientId = "test-client";
    private const string TestClientSecret = "test-secret";
    private const string TestTokenEndpoint = "https://provider.example.com/token";

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly DbContextOptions<ReeveDbContext> dbOptions;

    private readonly IServiceProvider serviceProvider;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly OAuthClientTokenRefreshRunner service;
    private readonly PluginOAuthOptions options;
    private CaptureAuditWriter auditWriter;
    private StubHttpMessageHandler tokenHttpHandler;

    private readonly IDataProtector dataProtector;

    public OAuthTokenRefreshHostedServiceTests()
    {
        options = new PluginOAuthOptions
        {
            RefreshAheadSeconds = 300,
            MaxTransientRefreshFailures = 3,
            MinSecondsBetweenRefreshAttempts = 60,
        };

        dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var services = new ServiceCollection();
        services.AddSingleton<DbContextOptions<ReeveDbContext>>(_ => dbOptions);
        services.AddScoped<ReeveDbContext>(sp =>
            new ReeveDbContext(sp.GetRequiredService<DbContextOptions<ReeveDbContext>>()));
        services.AddDataProtection();
        services.AddSingleton<PluginOAuthClientTokenStore>(sp =>
            new PluginOAuthClientTokenStore(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IDataProtectionProvider>(), new Reeve.Infrastructure.Observability.KnownSecretRegistry()));
        services.AddSingleton<IPluginOAuthClientTokenStore>(sp =>
            sp.GetRequiredService<PluginOAuthClientTokenStore>());
        services.AddScoped<IAuditWriter>(_ => auditWriter = new CaptureAuditWriter());
        serviceProvider = services.BuildServiceProvider();

        auditWriter = new CaptureAuditWriter();

        var dpProvider = serviceProvider.GetRequiredService<IDataProtectionProvider>();
        dataProtector = dpProvider.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);

        tokenHttpHandler = new StubHttpMessageHandler();
        httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(OAuthClientTokenRefreshRunner.RefreshClientName)
            .Returns(_ => new HttpClient(tokenHttpHandler));

        var logger = LoggerFactory.Create(_ => { }).CreateLogger<OAuthClientTokenRefreshRunner>();
        service = new OAuthClientTokenRefreshRunner(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(options),
            new SafeModeState(false, null),
            new OAuthReauthAlert(Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(), Substitute.For<IServiceScopeFactory>(), Substitute.For<ILogger<OAuthReauthAlert>>()),
            new Reeve.Infrastructure.Tests.Plugins.OAuth.FakeRemoteOAuthContexts(),
            logger);
    }

    public void Dispose() => (serviceProvider as IDisposable)?.Dispose();

    private ReeveDbContext CreateDbContext() => new ReeveDbContext(dbOptions);

    private async Task<(Guid instanceId, OAuthClientTokenRecord tokenRecord)> SeedInstanceWithTokenAsync(
        DateTimeOffset expiresAt,
        string? refreshToken = "refresh-token-abc")
    {
        await using var db = CreateDbContext();

        var instanceId = Guid.NewGuid();
        var pluginInstance = new PluginInstance(instanceId, "spotify", "Spotify", true, DateTimeOffset.UtcNow);
        db.PluginInstances.Add(pluginInstance);

        var encryptedAccess = dataProtector.Protect("access-token-original");
        var encryptedRefresh = refreshToken is null ? null : dataProtector.Protect(refreshToken);
        var tokenRecord = new OAuthClientTokenRecord(
            instanceId,
            encryptedAccess,
            encryptedRefresh,
            expiresAt,
            "user-read-playback-state",
            DateTimeOffset.UtcNow);
        db.OAuthClientTokens.Add(tokenRecord);
        await db.SaveChangesAsync();

        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
        {
            OAuthRefreshContextRegistry.Register(instanceId, new OAuthRefreshContext(
                TokenEndpoint: TestTokenEndpoint,
                ClientId: TestClientId,
                ClientSecret: TestClientSecret));
        }

        return (instanceId, tokenRecord);
    }

    private async Task<PluginInstance> GetPluginInstanceAsync(Guid instanceId)
    {
        await using var db = CreateDbContext();
        return await db.PluginInstances.AsNoTracking()
            .FirstAsync(p => p.Id == instanceId);
    }

    private async Task<OAuthClientTokenRecord?> GetTokenRecordAsync(Guid instanceId)
    {
        await using var db = CreateDbContext();
        return await db.OAuthClientTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PluginInstanceId == instanceId);
    }

    private OAuthClientTokenRefreshRunner CreateFreshRunner(int minSecondsBetweenAttempts = 0)
    {
        var logger = LoggerFactory.Create(_ => { }).CreateLogger<OAuthClientTokenRefreshRunner>();
        return new OAuthClientTokenRefreshRunner(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(new PluginOAuthOptions
            {
                RefreshAheadSeconds = 300,
                MaxTransientRefreshFailures = 3,
                MinSecondsBetweenRefreshAttempts = minSecondsBetweenAttempts,
            }),
            new SafeModeState(false, null),
            new OAuthReauthAlert(Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(), Substitute.For<IServiceScopeFactory>(), Substitute.For<ILogger<OAuthReauthAlert>>()),
            new Reeve.Infrastructure.Tests.Plugins.OAuth.FakeRemoteOAuthContexts(),
            logger);
    }

    [Fact]
    public async Task RefreshDueTokens_refreshes_token_expiring_within_threshold()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(4);
        var (instanceId, _) = await SeedInstanceWithTokenAsync(expiresAt);

        var newAccessToken = "new-access-token";
        var newExpiresIn = 3600;
        tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"access_token\":\"{newAccessToken}\",\"expires_in\":{newExpiresIn},\"token_type\":\"Bearer\"}}",
                System.Text.Encoding.UTF8, "application/json"),
        };

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);
        await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var updated = await GetTokenRecordAsync(instanceId);
        updated.Should().NotBeNull();
        updated!.ExpiresAt.Should().BeAfter(expiresAt,
            because: "the new expiry must be after the old one");
        updated.ExpiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RefreshDueTokens_sets_RequiresReauth_after_max_transient_failures()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        for (var i = 0; i < 3; i++)
        {
            tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{\"error\":\"server_error\"}", System.Text.Encoding.UTF8, "application/json"),
            };
            await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        }

        var instance = await GetPluginInstanceAsync(instanceId);
        instance.RequiresReauth.Should().BeTrue(
            because: "three consecutive transient failures must set RequiresReauth");

        auditWriter.Events.Should().Contain(e =>
            e.Action == "plugin.oauth.reauth_required",
            because: "audit event must be emitted on repeated failures");
    }

    [Fact]
    public async Task RefreshDueTokens_resets_counter_and_clears_RequiresReauth_on_success()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));
        {
            await using var seedDb = CreateDbContext();
            var seedInstance = await seedDb.PluginInstances.FirstAsync(p => p.Id == instanceId);
            seedInstance.SetRequiresReauth(true, DateTimeOffset.UtcNow);
            await seedDb.SaveChangesAsync();
        }

        tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"fresh-token\",\"expires_in\":3600,\"token_type\":\"Bearer\"}",
                System.Text.Encoding.UTF8, "application/json"),
        };

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var instance = await GetPluginInstanceAsync(instanceId);
        instance.RequiresReauth.Should().BeFalse(
            because: "successful refresh must clear RequiresReauth");

        auditWriter.Events.Should().NotContain(e => e.Action == "plugin.oauth.token_refreshed");
    }

    [Fact]
    public async Task RefreshDueTokens_invalid_grant_immediately_sets_RequiresReauth_and_clears_refresh_token()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));

        tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"invalid_grant\"}", System.Text.Encoding.UTF8, "application/json"),
        };

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var instance = await GetPluginInstanceAsync(instanceId);
        instance.RequiresReauth.Should().BeTrue(
            because: "invalid_grant must IMMEDIATELY set RequiresReauth without waiting 3 retries");

        var tokenRecord = await GetTokenRecordAsync(instanceId);
        tokenRecord!.RefreshTokenEncrypted.Should().BeNull(
            because: "refresh token must be cleared on invalid_grant to prevent retry loops");

        auditWriter.Events.Should().Contain(e =>
            e.Action == "plugin.oauth.reauth_required",
            because: "audit event must be emitted on invalid_grant");
    }

    [Fact]
    public async Task RefreshDueTokens_does_not_refresh_twice_within_min_interval()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));

        var callCount = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"access_token\":\"tok\",\"expires_in\":3600,\"token_type\":\"Bearer\"}",
                    System.Text.Encoding.UTF8, "application/json"),
            };
        };

        var guardedRunner = CreateFreshRunner(minSecondsBetweenAttempts: 60);

        await guardedRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await guardedRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        callCount.Should().Be(1,
            because: "idempotency guard must prevent double-refresh within MinSecondsBetweenRefreshAttempts");
    }

    [Fact]
    public async Task RefreshDueTokens_preserves_existing_refresh_token_when_provider_does_not_rotate()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(4),
            refreshToken: "original-refresh-token");

        tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"new-access\",\"expires_in\":3600}",
                System.Text.Encoding.UTF8, "application/json"),
        };

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);
        await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var tokenRecord = await GetTokenRecordAsync(instanceId);
        tokenRecord!.RefreshTokenEncrypted.Should().NotBeNull(
            because: "refresh token must be preserved when provider does not rotate");
    }

    [Fact]
    public async Task RefreshDueTokens_stores_new_refresh_token_when_provider_rotates()
    {
        var (instanceId, _) = await SeedInstanceWithTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(4),
            refreshToken: "original-refresh-token");

        tokenHttpHandler.NextResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"new-access\",\"refresh_token\":\"brand-new-refresh\",\"expires_in\":3600}",
                System.Text.Encoding.UTF8, "application/json"),
        };

        var freshRunner = CreateFreshRunner(minSecondsBetweenAttempts: 0);
        await freshRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var tokenRecord = await GetTokenRecordAsync(instanceId);
        tokenRecord!.RefreshTokenEncrypted.Should().NotBeNull();
        var decryptedRefresh = dataProtector.Unprotect(tokenRecord.RefreshTokenEncrypted!);
        decryptedRefresh.Should().Be("brand-new-refresh",
            because: "rotated refresh token from provider must replace the old one");
    }

    [Fact]
    public async Task RefreshDueTokens_is_idle_when_safe_mode_is_active()
    {
        await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));

        var callCount = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            callCount++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"access_token\":\"tok\",\"expires_in\":3600,\"token_type\":\"Bearer\"}",
                    System.Text.Encoding.UTF8, "application/json"),
            };
        };

        var logger = LoggerFactory.Create(_ => { }).CreateLogger<OAuthClientTokenRefreshRunner>();
        var safeModeRunner = new OAuthClientTokenRefreshRunner(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            Options.Create(options),
            new SafeModeState(true, null),
            new OAuthReauthAlert(Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>(), Substitute.For<IServiceScopeFactory>(), Substitute.For<ILogger<OAuthReauthAlert>>()),
            new Reeve.Infrastructure.Tests.Plugins.OAuth.FakeRemoteOAuthContexts(),
            logger);

        await safeModeRunner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        callCount.Should().Be(0,
            because: "safe mode must prevent any OAuth refresh");
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        public HttpResponseMessage? NextResponse { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? ResponseFactory { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (ResponseFactory is not null)
            {
                return Task.FromResult(ResponseFactory(request));
            }

            if (NextResponse is not null)
            {
                var resp = NextResponse;
                NextResponse = null;
                return Task.FromResult(resp);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{\"error\":\"server_error\"}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class CaptureAuditWriter : IAuditWriter
    {
        private readonly List<Reeve.Application.Auditing.AuditEntry> events = [];
        public IReadOnlyList<Reeve.Application.Auditing.AuditEntry> Events => events;

        public Task WriteAsync(Reeve.Application.Auditing.AuditEntry entry, CancellationToken cancellationToken)
        {
            events.Add(entry);
            return Task.CompletedTask;
        }
    }
}
