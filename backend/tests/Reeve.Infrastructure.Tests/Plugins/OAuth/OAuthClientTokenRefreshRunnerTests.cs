using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginAbstractions;
using System.Net;
using System.Net.Http;
using System.Text;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthClientTokenRefreshRunnerTests : IDisposable
{
    private const string TestClientId = "test-client";
    private const string TestClientSecret = "test-secret";
    private const string TestTokenEndpoint = "https://provider.example.com/token";

    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly DbContextOptions<ReeveDbContext> dbOptions;
    private readonly FailingSaveInterceptor failingSave = new();

    private readonly IServiceProvider serviceProvider;
    private readonly Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry issueRegistry = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
    private readonly Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory issueRegistries = Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>();
    private readonly IHttpClientFactory httpClientFactory;
    private readonly PluginOAuthOptions options;
    private CaptureAuditWriter auditWriter;
    private readonly StubHttpMessageHandler tokenHttpHandler;
    private readonly IDataProtector dataProtector;

    public OAuthClientTokenRefreshRunnerTests()
    {
        issueRegistries.Create(Arg.Any<Guid>()).Returns(issueRegistry);
        options = new PluginOAuthOptions
        {
            RefreshAheadSeconds = 300,
            MaxTransientRefreshFailures = 3,
            MinSecondsBetweenRefreshAttempts = 60,
        };

        dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(failingSave)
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
        auditWriter = new CaptureAuditWriter();
        services.AddScoped<IAuditWriter>(_ => auditWriter);
        serviceProvider = services.BuildServiceProvider();

        var dpProvider = serviceProvider.GetRequiredService<IDataProtectionProvider>();
        dataProtector = dpProvider.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);

        tokenHttpHandler = new StubHttpMessageHandler();
        httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(OAuthClientTokenRefreshRunner.RefreshClientName)
            .Returns(_ => new HttpClient(tokenHttpHandler));
    }

    public void Dispose() => (serviceProvider as IDisposable)?.Dispose();

    private ReeveDbContext CreateDbContext() => new ReeveDbContext(dbOptions);

    private async Task<Guid> SeedInstanceWithTokenAsync(
        DateTimeOffset expiresAt,
        bool requiresReauth = false,
        string pluginTypeId = "spotify",
        string? refreshToken = "refresh-token-abc",
        bool localContext = true)
    {
        await using var db = CreateDbContext();

        var instanceId = Guid.NewGuid();
        var pluginInstance = new PluginInstance(instanceId, pluginTypeId, pluginTypeId, true, DateTimeOffset.UtcNow);
        if (requiresReauth)
        {
            pluginInstance.SetRequiresReauth(true, DateTimeOffset.UtcNow);
        }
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

        if (localContext)
        {
            using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
            {
                OAuthRefreshContextRegistry.Register(instanceId, new OAuthRefreshContext(
                    TokenEndpoint: TestTokenEndpoint,
                    ClientId: TestClientId,
                    ClientSecret: TestClientSecret));
            }
        }

        return instanceId;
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

    private OAuthClientTokenRefreshRunner CreateFreshRunner(
        int minSecondsBetweenAttempts = 0, ILogger<OAuthClientTokenRefreshRunner>? logger = null, IRemoteOAuthRefreshContexts? remoteContexts = null)
    {
        logger ??= LoggerFactory.Create(_ => { }).CreateLogger<OAuthClientTokenRefreshRunner>();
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
            ReauthAlert(),
            remoteContexts ?? new FakeRemoteOAuthContexts(),
            logger);
    }

    private OAuthReauthAlert ReauthAlert() =>
        new(issueRegistries, serviceProvider.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ILogger<OAuthReauthAlert>>());

    private static HttpResponseMessage ServiceUnavailable() =>
        new(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("{\"error\":\"server_error\"}", System.Text.Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage InvalidGrant() =>
        new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"invalid_grant\"}", System.Text.Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Ok(string accessToken) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"access_token\":\"{accessToken}\",\"expires_in\":3600,\"token_type\":\"Bearer\"}}",
                System.Text.Encoding.UTF8, "application/json"),
        };

    [Fact]
    public async Task Transient_failure_keeps_refresh_token_and_self_heals()
    {
        var instanceId = await SeedInstanceWithTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(4),
            refreshToken: "refresh-token-live");

        var failingTicks = options.MaxTransientRefreshFailures + 1;
        var attempts = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            attempts++;
            return attempts <= failingTicks ? ServiceUnavailable() : Ok("healed-access");
        };

        var runner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        for (var i = 0; i < failingTicks; i++)
        {
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        }

        var afterOutage = await GetTokenRecordAsync(instanceId);
        afterOutage!.RefreshTokenEncrypted.Should().NotBeNull(
            because: "a transient 5xx failure must NOT clear the refresh token");

        attempts.Should().Be(failingTicks,
            because: "with the token retained the record stays due and is retried every tick");

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var healed = await GetTokenRecordAsync(instanceId);
        healed!.RefreshTokenEncrypted.Should().NotBeNull();
        healed.ExpiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(1), TimeSpan.FromSeconds(30),
            because: "a later tick after the outage refreshes the token (self-heal)");
        auditWriter.Events.Should().NotContain(e => e.Action == "plugin.oauth.token_refreshed",
            because: "a refresh that worked is not an event");
        var instance = await GetPluginInstanceAsync(instanceId);
        instance.RequiresReauth.Should().BeFalse(
            because: "a successful self-heal refresh clears any transient RequiresReauth flag");
        auditWriter.Events.Count(e => e.Action == "plugin.oauth.reauth_cleared").Should().Be(1,
            because: "the recovery from RequiresReauth is the one refresh outcome that is an event");
        Received.InOrder(() =>
        {
            issueRegistry.RaiseIssueAsync(Arg.Is<Reeve.PluginAbstractions.Repairs.IssueReport>(r => r.Code == OAuthReauthAlert.Code), Arg.Any<CancellationToken>());
            issueRegistry.ClearIssueAsync(OAuthReauthAlert.Code, Arg.Any<CancellationToken>());
        });
    }

    public enum BrokenRow { Undecryptable, UnparseableSuccessBody }

    [Theory]
    [InlineData(BrokenRow.Undecryptable)]
    [InlineData(BrokenRow.UnparseableSuccessBody)]
    public async Task A_broken_row_fails_alone_and_counts_toward_reauthorisation(BrokenRow broken)
    {
        var brokenId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(1), refreshToken: "refresh-broken");
        var healthyId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(2), refreshToken: "refresh-healthy");
        if (broken == BrokenRow.Undecryptable)
        {
            await using var db = CreateDbContext();
            var row = await db.OAuthClientTokens.SingleAsync(t => t.PluginInstanceId == brokenId);
            row.Update("not-a-protected-payload", "not-a-protected-payload", row.ExpiresAt, row.ScopeSpaceSeparated,
                DateTimeOffset.UtcNow, preserveRefreshTokenIfNull: false);
            await db.SaveChangesAsync();
        }
        tokenHttpHandler.ResponseFactory = request =>
        {
            var form = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return form.Contains("refresh-broken", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>proxy</html>", Encoding.UTF8, "text/html") }
                : Ok("healthy-access");
        };
        var runner = CreateFreshRunner();

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var healthy = await GetTokenRecordAsync(healthyId);
        dataProtector.Unprotect(healthy!.AccessTokenEncrypted).Should().Be("healthy-access");
        (await GetPluginInstanceAsync(brokenId)).RequiresReauth.Should().BeTrue();
        auditWriter.Events.Should().ContainSingle(e => e.Action == "plugin.oauth.reauth_required" && e.EntityId == brokenId);
    }

    [Fact]
    public async Task A_failing_flag_write_for_one_row_does_not_stop_the_rows_after_it()
    {
        var brokenId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(1), refreshToken: "refresh-broken");
        var healthyId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(2), refreshToken: "refresh-healthy");
        await using (var db = CreateDbContext())
        {
            var row = await db.OAuthClientTokens.SingleAsync(t => t.PluginInstanceId == brokenId);
            row.Update("not-a-protected-payload", "not-a-protected-payload", row.ExpiresAt, row.ScopeSpaceSeparated,
                DateTimeOffset.UtcNow, preserveRefreshTokenIfNull: false);
            await db.SaveChangesAsync();
        }
        auditWriter.ThrowOnAction = "plugin.oauth.reauth_required";
        tokenHttpHandler.ResponseFactory = _ => Ok("healthy-access");
        var runner = CreateFreshRunner();

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        auditWriter.Events.Should().Contain(e => e.Action == "plugin.oauth.reauth_required" && e.EntityId == brokenId);
        var healthy = await GetTokenRecordAsync(healthyId);
        dataProtector.Unprotect(healthy!.AccessTokenEncrypted).Should().Be("healthy-access");
    }

    [Fact]
    public async Task A_failure_whose_flag_write_fails_is_counted_once()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), refreshToken: "refresh-live");
        auditWriter.ThrowOnAction = "plugin.oauth.reauth_required";
        tokenHttpHandler.ResponseFactory = _ => ServiceUnavailable();
        var runner = CreateFreshRunner();

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await using (var db = CreateDbContext())
        {
            var instance = await db.PluginInstances.SingleAsync(p => p.Id == instanceId);
            instance.SetRequiresReauth(false, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var last = auditWriter.Events.Last(e => e.Action == "plugin.oauth.reauth_required");
        last.Metadata!.GetType().GetProperty("failures")!.GetValue(last.Metadata).Should().Be(options.MaxTransientRefreshFailures + 1);
    }

    [Fact]
    public async Task An_undecryptable_row_whose_flag_write_failed_is_flagged_on_a_later_tick()
    {
        var brokenId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(1), refreshToken: "refresh-broken");
        await using (var db = CreateDbContext())
        {
            var row = await db.OAuthClientTokens.SingleAsync(t => t.PluginInstanceId == brokenId);
            row.Update("not-a-protected-payload", "not-a-protected-payload", row.ExpiresAt, row.ScopeSpaceSeparated,
                DateTimeOffset.UtcNow, preserveRefreshTokenIfNull: false);
            await db.SaveChangesAsync();
        }
        var runner = CreateFreshRunner();
        failingSave.Active = true;

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        (await GetPluginInstanceAsync(brokenId)).RequiresReauth.Should().BeFalse("the flag write failed");

        failingSave.Active = false;
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        (await GetPluginInstanceAsync(brokenId)).RequiresReauth.Should().BeTrue();
    }

    [Fact]
    public async Task A_flag_whose_audit_write_failed_still_raises_the_alert()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), refreshToken: "refresh-live");
        auditWriter.ThrowOnAction = "plugin.oauth.reauth_required";
        tokenHttpHandler.ResponseFactory = _ => ServiceUnavailable();
        var runner = CreateFreshRunner();

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeTrue();
        await issueRegistry.Received().RaiseIssueAsync(
            Arg.Is<Reeve.PluginAbstractions.Repairs.IssueReport>(r => r.Code == OAuthReauthAlert.Code), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_undecryptable_row_is_not_tried_again_once_flagged_until_new_tokens_are_saved()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(1), refreshToken: "refresh-broken");
        await using (var db = CreateDbContext())
        {
            var row = await db.OAuthClientTokens.SingleAsync(t => t.PluginInstanceId == instanceId);
            row.Update("not-a-protected-payload", "not-a-protected-payload", row.ExpiresAt, row.ScopeSpaceSeparated,
                DateTimeOffset.UtcNow.AddMinutes(-1), preserveRefreshTokenIfNull: false);
            await db.SaveChangesAsync();
        }
        tokenHttpHandler.ResponseFactory = _ => Ok("fresh-access");
        var logger = new WarningCounter();
        var runner = CreateFreshRunner(logger: logger);
        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeTrue();
        var warningsWhenFlagged = logger.Warnings;

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        logger.Warnings.Should().Be(warningsWhenFlagged, "a row that cannot be decrypted fails the same way on every tick");
        await serviceProvider.GetRequiredService<PluginOAuthClientTokenStore>().SaveAsync(instanceId,
            new OAuthClientTokenSet("signed-in-again", "refresh-new", DateTimeOffset.UtcNow.AddMinutes(1), "read"), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        dataProtector.Unprotect((await GetTokenRecordAsync(instanceId))!.AccessTokenEncrypted).Should().Be("fresh-access");
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
    }

    [Fact]
    public async Task A_routine_successful_refresh_writes_no_row()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));
        tokenHttpHandler.ResponseFactory = _ => Ok("fresh-access");

        await CreateFreshRunner(minSecondsBetweenAttempts: 0).RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        (await GetTokenRecordAsync(instanceId))!.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(30));
        auditWriter.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_context_only_the_host_of_the_pool_holds_is_read_from_it_and_used_for_the_refresh()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), localContext: false);
        var remote = new FakeRemoteOAuthContexts { Pooled = true, Answer = new OAuthRefreshContext("https://host.example.com/token", "remote-client", "remote-secret") };
        var sent = new List<(Uri? Uri, string Form)>();
        tokenHttpHandler.ResponseFactory = request =>
        {
            sent.Add((request.RequestUri, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
            return Ok("fresh-from-remote");
        };

        await CreateFreshRunner(remoteContexts: remote).RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var request = sent.Should().ContainSingle().Subject;
        request.Uri.Should().Be(new Uri("https://host.example.com/token"));
        request.Form.Should().Contain("client_id=remote-client").And.Contain("client_secret=remote-secret");
        dataProtector.Unprotect((await GetTokenRecordAsync(instanceId))!.AccessTokenEncrypted).Should().Be("fresh-from-remote");
        remote.Reads.Should().Be(1);
    }

    [Fact]
    public async Task A_pooled_instance_reads_only_its_pool_though_this_process_holds_an_older_context_of_the_in_process_run()
    {
        await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));
        var remote = new FakeRemoteOAuthContexts { Pooled = true, Answer = new OAuthRefreshContext("https://host.example.com/token", "pooled-client", "pooled-secret") };
        var sent = new List<string>();
        tokenHttpHandler.ResponseFactory = request =>
        {
            sent.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return Ok("fresh-from-pool");
        };

        await CreateFreshRunner(remoteContexts: remote).RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        sent.Should().ContainSingle().Which.Should().Contain("client_secret=pooled-secret").And.NotContain(TestClientSecret);
    }

    [Fact]
    public async Task A_pooled_instance_whose_pool_holds_no_context_is_skipped_though_this_process_holds_one()
    {
        await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));
        var remote = new FakeRemoteOAuthContexts { Pooled = true };
        var requests = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            requests++;
            return Ok("never");
        };

        await CreateFreshRunner(remoteContexts: remote).RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        requests.Should().Be(0);
    }

    [Fact]
    public async Task A_context_this_process_holds_is_used_without_asking_the_host()
    {
        await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4));
        var remote = new FakeRemoteOAuthContexts { Answer = new OAuthRefreshContext("https://host.example.com/token", "remote-client", "remote-secret") };
        tokenHttpHandler.ResponseFactory = _ => Ok("fresh-local");

        await CreateFreshRunner(remoteContexts: remote).RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        remote.Reads.Should().Be(0);
    }

    [Fact]
    public async Task An_instance_with_no_context_here_and_none_from_the_host_is_skipped_without_a_request_or_a_failure()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), localContext: false);
        var requests = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            requests++;
            return ServiceUnavailable();
        };
        var runner = CreateFreshRunner(remoteContexts: new FakeRemoteOAuthContexts());

        for (var tick = 0; tick <= options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        requests.Should().Be(0);
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
        auditWriter.Events.Should().BeEmpty();
    }

    public enum PoolOutcome { NotRunning, Unreachable, Unconfirmed, Failed }

    [Theory]
    [InlineData(PoolOutcome.NotRunning)]
    [InlineData(PoolOutcome.Unreachable)]
    [InlineData(PoolOutcome.Unconfirmed)]
    [InlineData(PoolOutcome.Failed)]
    public async Task A_read_of_the_pool_that_fails_moves_no_reauthorisation_count(PoolOutcome outcome)
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), localContext: false);
        var pooled = new ScriptedPooledInstance(instanceId);
        pooled.Fails(new PooledPluginCallException(outcome switch
        {
            PoolOutcome.NotRunning => "plugin_instance_unknown",
            PoolOutcome.Unreachable => "session_ended",
            PoolOutcome.Unconfirmed => "deadline_exceeded",
            _ => "handler_failed",
        }, "The read failed."));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(instanceId).Returns(pooled.Instance);
        var remote = new RemoteOAuthRefreshContexts(new Lazy<IPluginInstanceManager>(manager), NullLogger<RemoteOAuthRefreshContexts>.Instance);
        var requests = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            requests++;
            return ServiceUnavailable();
        };
        var runner = CreateFreshRunner(remoteContexts: remote);

        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        requests.Should().Be(0);

        pooled.Answers(new OAuthRefreshContextAnswer(new OAuthRefreshContext(TestTokenEndpoint, TestClientId, TestClientSecret)));
        for (var tick = 0; tick < options.MaxTransientRefreshFailures - 1; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        requests.Should().Be(options.MaxTransientRefreshFailures - 1);
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
        auditWriter.Events.Should().NotContain(e => e.Action == "plugin.oauth.reauth_required");
    }

    [Fact]
    public async Task RequiresReauth_instance_still_skipped_and_not_re_audited()
    {
        var instanceId = await SeedInstanceWithTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(4),
            refreshToken: "revoked-refresh");

        var attempts = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            attempts++;
            return InvalidGrant();
        };

        var runner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var flagged = await GetPluginInstanceAsync(instanceId);
        flagged.RequiresReauth.Should().BeTrue(because: "invalid_grant flags the instance for re-auth");
        var attemptsAfterFlag = attempts;

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        attempts.Should().Be(attemptsAfterFlag,
            because: "a genuinely permanently-failing instance must be skipped on later ticks");
        auditWriter.Events.Count(e =>
            e.Action == "plugin.oauth.reauth_required" && e.EntityId == instanceId)
            .Should().Be(1, because: "the reauth_required transition must be audited exactly once");
        issueRegistries.Received(1).Create(instanceId);
        await issueRegistry.Received(1).RaiseIssueAsync(
            Arg.Is<Reeve.PluginAbstractions.Repairs.IssueReport>(r => r.Code == OAuthReauthAlert.Code), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_alert_that_could_not_be_raised_is_raised_on_the_next_pass_while_the_flag_holds()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), refreshToken: "revoked-refresh");
        tokenHttpHandler.ResponseFactory = _ => InvalidGrant();
        var raises = 0;
        issueRegistry.RaiseIssueAsync(Arg.Any<Reeve.PluginAbstractions.Repairs.IssueReport>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++raises == 1 ? Task.FromException(new InvalidOperationException("alert store down")) : Task.CompletedTask);
        var runner = CreateFreshRunner();

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeTrue();
        raises.Should().Be(2, "the failed raise is tried again once, and a raised alert is not raised again");
    }

    [Fact]
    public async Task One_failure_after_signing_in_again_does_not_flag_the_instance_again()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), refreshToken: "refresh-live");
        tokenHttpHandler.ResponseFactory = _ => ServiceUnavailable();
        var runner = CreateFreshRunner();
        for (var tick = 0; tick < options.MaxTransientRefreshFailures; tick++)
            await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeTrue();

        await serviceProvider.GetRequiredService<PluginOAuthClientTokenStore>().SaveAsync(instanceId,
            new OAuthClientTokenSet("signed-in-again", "refresh-new", DateTimeOffset.UtcNow.AddMinutes(1), "read"), CancellationToken.None);
        await ReauthAlert().ReauthorisedAsync(instanceId, Guid.NewGuid(), CancellationToken.None);
        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidGrant_audit_not_repeated_for_already_flagged_instance()
    {
        var instanceId = await SeedInstanceWithTokenAsync(
            DateTimeOffset.UtcNow.AddMinutes(4),
            requiresReauth: true,
            refreshToken: "stale-refresh");

        var attempts = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            attempts++;
            return InvalidGrant();
        };

        var runner = CreateFreshRunner(minSecondsBetweenAttempts: 0);

        await runner.RefreshDueTokensAsync(new TestOwnedContext(), CancellationToken.None);

        var record = await GetTokenRecordAsync(instanceId);
        record!.RefreshTokenEncrypted.Should().BeNull(
            because: "invalid_grant must still clear the residual refresh token");
        attempts.Should().Be(1, because: "the still-due instance is attempted exactly once");

        auditWriter.Events.Count(e =>
            e.Action == "plugin.oauth.reauth_required" && e.EntityId == instanceId)
            .Should().Be(0,
                because: "an already-flagged instance must not be re-audited every invalid_grant tick (review minor)");
    }

    [Fact]
    public async Task No_request_is_sent_and_nothing_is_saved_once_the_tenure_has_ended()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(4);
        var instanceId = await SeedInstanceWithTokenAsync(expires);
        var requests = 0;
        tokenHttpHandler.ResponseFactory = _ =>
        {
            requests++;
            return Ok("fresh-access");
        };
        var tenure = new TestOwnedContext();
        tenure.Revoke();

        var act = () => CreateFreshRunner().RefreshDueTokensAsync(tenure, CancellationToken.None);

        await act.Should().ThrowAsync<OwnershipLostException>();
        requests.Should().Be(0, "the check runs before the request, so a stopping replica spends no token");
        (await GetTokenRecordAsync(instanceId))!.ExpiresAt.Should().BeCloseTo(expires, TimeSpan.FromSeconds(1));
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse(
            "a refused check is not a transport failure and must not count against the instance");
    }

    [Fact]
    public async Task A_response_received_after_the_stop_began_is_still_saved_and_audited()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), requiresReauth: true);
        var tenure = new TestOwnedContext();
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var bodyRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tokenHttpHandler.ResponseFactory = _ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StopDuringReadStream(
                    Encoding.UTF8.GetBytes("{\"access_token\":\"rotated-access\",\"expires_in\":3600}"),
                    () => { tenure.Revoke(); stop.Cancel(); bodyRead.TrySetResult(); })),
            };
        };

        await CreateFreshRunner().RefreshDueTokensAsync(tenure, stop.Token);

        await bodyRead.Task;
        requests.Should().Be(1);
        tenure.Checks.Should().Be(1, "only the check before the request ran; the rotated token is saved without one");
        (await GetTokenRecordAsync(instanceId))!.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(30),
            "the provider has already spent the old token");
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
        auditWriter.Events.Should().ContainSingle(e => e.Action == "plugin.oauth.reauth_cleared");
    }

    [Fact]
    public async Task A_failure_save_is_also_refused_once_the_tenure_has_ended()
    {
        var instanceId = await SeedInstanceWithTokenAsync(DateTimeOffset.UtcNow.AddMinutes(4), refreshToken: "revoked");
        tokenHttpHandler.ResponseFactory = _ => InvalidGrant();
        var tenure = new TestOwnedContext { OnCheck = n => { if (n == 2) throw new OwnershipLostException(); } };

        var act = () => CreateFreshRunner().RefreshDueTokensAsync(tenure, CancellationToken.None);

        await act.Should().ThrowAsync<OwnershipLostException>();
        (await GetTokenRecordAsync(instanceId))!.RefreshTokenEncrypted.Should().NotBeNull("the clearing save did not run");
        (await GetPluginInstanceAsync(instanceId)).RequiresReauth.Should().BeFalse();
        auditWriter.Events.Should().BeEmpty();
    }

    private sealed class FailingSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Active { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Active && eventData.Context!.ChangeTracker.Entries<PluginInstance>().Any(e => e.State == EntityState.Modified))
                throw new InvalidOperationException("database unavailable");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class WarningCounter : ILogger<OAuthClientTokenRefreshRunner>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings++;
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? ResponseFactory { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (ResponseFactory is not null)
            {
                return Task.FromResult(ResponseFactory(request));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("{\"error\":\"server_error\"}", System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class StopDuringReadStream(byte[] body, Action onRead) : Stream
    {
        private int position;
        private bool stopped;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!stopped)
            {
                stopped = true;
                onRead();
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var count = Math.Min(buffer.Length, body.Length - position);
            body.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => body.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CaptureAuditWriter : IAuditWriter
    {
        private readonly List<Reeve.Application.Auditing.AuditEntry> events = [];
        public IReadOnlyList<Reeve.Application.Auditing.AuditEntry> Events => events;

        public string? ThrowOnAction { get; set; }

        public Task WriteAsync(Reeve.Application.Auditing.AuditEntry entry, CancellationToken cancellationToken)
        {
            events.Add(entry);
            if (entry.Action == ThrowOnAction)
            {
                throw new InvalidOperationException("database unavailable");
            }
            return Task.CompletedTask;
        }
    }
}
