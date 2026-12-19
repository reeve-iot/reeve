using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.PoolCluster;

[Collection("IntegrationTests")]
public sealed class PoolClusterAuthenticationTests : IClassFixture<PoolClusterHost>
{
    private readonly ReeveApiFactory factory;
    private readonly PoolClusterRig rig;

    public PoolClusterAuthenticationTests(ReeveApiFactory factory, PoolClusterHost host)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        rig = new PoolClusterRig(factory, host);
    }

    public static TheoryData<string> Routes() => new()
    {
        PoolClusterRoutes.MembershipInitialize,
        PoolClusterRoutes.MembershipCleanup,
        PoolClusterRoutes.MembershipReadRow,
        PoolClusterRoutes.MembershipReadAll,
        PoolClusterRoutes.MembershipInsert,
        PoolClusterRoutes.MembershipUpdate,
        PoolClusterRoutes.MembershipIAmAlive,
        PoolClusterRoutes.StorageRead,
        PoolClusterRoutes.StorageWrite,
        PoolClusterRoutes.StorageClear,
        PoolClusterRoutes.Certificate,
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_missing_malformed_or_unknown_token_is_answered_401_on_every_route(string route)
    {
        using var missing = await rig.RawPostAsync(route, null);
        using var malformed = await rig.RawPostAsync(route, "not-a-pool-token");
        using var unknown = await rig.RawPostAsync(route, PoolTokens.Generate().Raw);

        missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        malformed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_revoked_token_is_answered_401_on_every_route(string route)
    {
        var pool = await rig.DeployAsync();
        await rig.RotateTokenAsync(pool.Id);

        using var response = await rig.RawPostAsync(route, pool.Token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task The_token_of_a_deleted_pool_is_answered_401_on_every_route(string route)
    {
        var pool = await rig.DeployAsync();
        await rig.DeleteAsync(pool.Id);

        using var response = await rig.RawPostAsync(route, pool.Token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_pool_host_ends_with_the_revoked_token_exit_when_its_token_is_revoked()
    {
        var pool = await rig.DeployAsync();
        await pool.Membership.InitializeMembershipTable(true);
        pool.Exits.Should().BeEmpty();
        await rig.RotateTokenAsync(pool.Id);

        var call = () => pool.Membership.ReadAll();

        await call.Should().ThrowAsync<PoolTokenRevokedException>();
        pool.Exits.Should().Equal(PoolHostExitCodes.TokenRevoked);
    }

    [Fact]
    public async Task Failed_authentications_from_one_source_are_limited_with_429()
    {
        using var limited = rig.WithPermits(2);

        using var first = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var second = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var third = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);

        first.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_refused_credential_and_the_first_refusal_by_the_limit_are_logged_as_warnings_once_the_limit_stops_the_flood()
    {
        var logs = new CapturedLogs();
        using var limited = PoolClusterRig.WithPermits(factory, 2, services =>
        {
            services.RemoveAll<ILoggerFactory>();
            services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(builder => builder.AddProvider(logs)));
        });

        using var missing = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, null, host: limited);
        using var invalid = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var firstLimited = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);
        using var secondLimited = await rig.RawPostAsync(PoolClusterRoutes.MembershipReadAll, PoolTokens.Generate().Raw, host: limited);

        firstLimited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        secondLimited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var warnings = logs.Warnings("Reeve.Pools.Cluster");
        warnings.Should().ContainSingle(text => text.Contains("No pool cluster credential was presented"));
        warnings.Should().ContainSingle(text => text.Contains("credential presented") && text.Contains("is not valid"));
        warnings.Should().ContainSingle(text => text.Contains("rate limit exceeded"));
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly List<(string Category, LogLevel Level, string Text)> lines = [];

        public IReadOnlyList<string> Warnings(string category)
        {
            lock (lines)
            {
                return [.. lines.Where(line => line.Category == category && line.Level == LogLevel.Warning).Select(line => line.Text)];
            }
        }

        public ILogger CreateLogger(string categoryName) => new Capturing(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Capturing(CapturedLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.lines)
                {
                    owner.lines.Add((category, logLevel, formatter(state, exception)));
                }
            }
        }
    }

    [Fact]
    public async Task Admitted_calls_do_not_use_up_the_limit()
    {
        using var limited = rig.WithPermits(2);
        var pool = await rig.DeployAsync();

        for (var call = 0; call < 6; call++)
        {
            using var response = await rig.RawPostAsync(PoolClusterRoutes.MembershipInitialize, pool.Token, "{\"tryInitTableVersion\":true}", limited);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }
}
