using System.Net.WebSockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using static Reeve.Api.IntegrationTests.PoolDial;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PoolGatewayWebSocketTests
{
    private readonly ReeveApiFactory factory;

    public PoolGatewayWebSocketTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A_request_that_is_not_a_web_socket_is_refused_with_400()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ws/pools/{NewPoolId()}");

        ((int)response.StatusCode).Should().Be(400);
    }

    [Fact]
    public async Task A_pool_id_that_does_not_match_the_pattern_is_refused_with_404()
    {
        var failure = await FailureOfAsync(factory, "Bad_Id", PoolTokens.Generate().Raw);

        failure.Should().Contain("404");
    }

    [Fact]
    public async Task A_dial_of_default_without_a_pool_row_is_refused_with_401_like_the_dial_of_any_id_without_a_row()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            database.PluginPoolAssignments.RemoveRange(await database.PluginPoolAssignments.Where(assignment => assignment.PoolId == "default").ToListAsync());
            database.PluginPools.RemoveRange(await database.PluginPools.Where(pool => pool.Id == "default").ToListAsync());
            await database.SaveChangesAsync();
        }

        var failure = await FailureOfAsync(factory, "default", PoolTokens.Generate().Raw);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_pool_row_named_default_is_admitted_with_its_row_token_and_publishes_the_replica()
    {
        await using var host = HostWith();
        var token = await SetTokenOfAsync(host, "default");
        var minted = Guid.NewGuid();

        await using var dial = await DialAsync(host, "default", token, minted);

        dial.Ack.Accepted.Should().BeTrue();
        var replica = await host.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync("default", CancellationToken.None).WaitAsync(HangGuard);
        replica.PoolId.Should().Be("default");
        replica.ReplicaId.Value.Should().Be(minted);
    }

    [Fact]
    public async Task A_dial_of_an_id_without_a_row_is_refused_with_401_and_one_warning_per_dial_that_names_only_pools()
    {
        var wrong = PoolTokens.Generate().Raw;
        var logs = new CapturedLogEvents();
        await using var host = HostWith(logs);
        var garage = NewPoolId();
        var garageToken = await InsertPoolAsync(host, garage);

        var withWrong = await FailureOfAsync(host, "ghost", wrong);
        var withRow = await FailureOfAsync(host, "ghost", garageToken);
        var unparsed = await FailureOfAsync(host, "ghost", "not-a-pool-token");

        withWrong.Should().Contain("401");
        withRow.Should().Contain("401");
        unparsed.Should().Contain("401");
        logs.Count(LogEventLevel.Warning, "A pool gateway credential for '{PoolId}' is not valid.", "ghost").Should().Be(2);
        logs.Count(LogEventLevel.Warning, "The pool gateway credential presented for '{PoolId}' belongs to another pool, '{OwnerPoolId}'.", "ghost", garage).Should().Be(1);
        foreach (var secret in new[] { wrong, garageToken })
        {
            logs.Events.Any(entry => entry.Text.Contains(secret, StringComparison.Ordinal)).Should().BeFalse("no log event holds a token");
            logs.Events.Any(entry => entry.Text.Contains(PoolTokens.Hash(secret), StringComparison.Ordinal)).Should().BeFalse("no log event holds the hash of a token");
        }
    }

    [Fact]
    public async Task The_token_of_default_does_not_open_another_pool()
    {
        await using var host = HostWith();
        var token = await SetTokenOfAsync(host, "default");
        var garage = NewPoolId();
        await InsertPoolAsync(host, garage);

        var failure = await FailureOfAsync(host, garage, token);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_refused_dial_is_charged_to_the_caller_like_any_refused_dial()
    {
        await using var host = HostWith(permits: 2);

        var first = await FailureOfAsync(host, "ghost", PoolTokens.Generate().Raw);
        var second = await FailureOfAsync(host, "ghost", PoolTokens.Generate().Raw);
        var third = await FailureOfAsync(host, "ghost", PoolTokens.Generate().Raw);

        first.Should().Contain("401");
        second.Should().Contain("401");
        third.Should().Contain("429");
    }

    [Fact]
    public async Task Rotating_the_token_of_the_pool_default_closes_its_session()
    {
        await using var host = HostWith();
        var token = await SetTokenOfAsync(host, "default");
        await using var dial = await DialAsync(host, "default", token);
        var stream = dial.Stream;
        dial.Ack.Accepted.Should().BeTrue();
        await host.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync("default", CancellationToken.None).WaitAsync(HangGuard);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);

        await SetTokenOfAsync(host, "default");

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
    }

    [Fact]
    public async Task No_log_line_of_an_accepted_dial_of_default_holds_the_token_or_its_hash()
    {
        var logs = new CapturedLogEvents();
        await using var host = HostWith(logs);
        var token = await SetTokenOfAsync(host, "default");

        await using var dial = await DialAsync(host, "default", token);

        dial.Ack.Accepted.Should().BeTrue();
        logs.Events.Should().NotBeEmpty("the sink received the host's events");
        logs.Events.Any(entry => entry.Text.Contains(token, StringComparison.Ordinal)).Should().BeFalse("no log event holds a token");
        logs.Events.Any(entry => entry.Text.Contains(PoolTokens.Hash(token), StringComparison.Ordinal)).Should().BeFalse("no log event holds the hash of a token");
    }

    private WebApplicationFactory<Program> HostWith(CapturedLogEvents? logs = null, int? permits = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            if (permits is not null)
            {
                builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", permits.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                builder.UseSetting("Workloads:Gateway:HandshakeRateLimitWindowSeconds", "3600");
            }

            if (logs is not null)
            {
                builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs));
            }
        });

    private static async Task<string> SetTokenOfAsync(WebApplicationFactory<Program> host, string poolId)
    {
        var token = PoolTokens.Generate();
        using var scope = host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await database.PluginPools.SingleAsync(pool => pool.Id == poolId);
        row.ReplaceTokenHash(token.Hash);
        await database.SaveChangesAsync();
        return token.Raw;
    }

    [Fact]
    public async Task A_clustered_host_admits_the_dial_and_publishes_the_pool()
    {
        await using var clustered = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", $"pool-gateway-{Guid.NewGuid():N}");
            builder.UseSetting("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve-workloads");
            builder.UseSetting("Managed:WorkloadProviders:Kubernetes:ConnectionMode", "inCluster");
            builder.UseSetting("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "");
            builder.UseSetting("Managed:WorkloadOrchestrator:Provider", "kubernetes");
        });
        await clustered.Services.WaitUntilServingAsync();
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(clustered, poolId);

        await using var dial = await DialAsync(clustered, poolId, token);

        dial.Ack.Accepted.Should().BeTrue();
        var replica = await clustered.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
        replica.PoolId.Should().Be(poolId);
    }

    [Fact]
    public async Task A_host_that_began_to_stop_refuses_the_dial_with_503()
    {
        var hold = new StoppingHold();
        await using var stopping = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<IHostedService>(hold)));
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(stopping, poolId);
        stopping.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        string failure;
        try
        {
            failure = await FailureOfAsync(stopping, poolId, token);
        }
        finally
        {
            hold.Release();
        }

        failure.Should().Contain("503");
    }

    private sealed class StoppingHold : IHostedLifecycleService
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => released.TrySetResult();

        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => released.Task;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task Handshakes_past_the_limit_of_the_pool_gateway_are_refused_with_429()
    {
        await using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", "2"));
        var poolId = NewPoolId();

        var first = await FailureOfAsync(limited, poolId, bearer: null);
        var second = await FailureOfAsync(limited, poolId, bearer: null);
        var third = await FailureOfAsync(limited, poolId, bearer: null);

        first.Should().Contain("401");
        second.Should().Contain("401");
        third.Should().Contain("429");
    }

    [Fact]
    public async Task An_accepted_handshake_gives_its_attempt_back()
    {
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", "2");
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitWindowSeconds", "3600");
        });
        var replicas = limited.Services.GetRequiredService<IPoolReplicas>();

        for (var dialed = 0; dialed < 3; dialed++)
        {
            var poolId = NewPoolId();
            var token = await InsertPoolAsync(limited, poolId);
            var dial = await DialAsync(limited, poolId, token);
            dial.Ack.Accepted.Should().BeTrue();
            await replicas.WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
            await dial.DisposeAsync();
        }
    }

    [Fact]
    public async Task Handshakes_past_the_limit_write_one_warning_when_the_source_passes_the_limit()
    {
        var logs = new CapturedLogEvents();
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", "1");
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitWindowSeconds", "3600");
            builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs));
        });
        var poolId = NewPoolId();

        var first = await FailureOfAsync(limited, poolId, bearer: null);
        var second = await FailureOfAsync(limited, poolId, bearer: null);
        var third = await FailureOfAsync(limited, poolId, bearer: null);
        var fourth = await FailureOfAsync(limited, poolId, bearer: null);

        first.Should().Contain("401");
        second.Should().Contain("429");
        third.Should().Contain("429");
        fourth.Should().Contain("429");
        logs.Count(LogEventLevel.Warning, "Pool gateway handshake rate limit exceeded for source {Source} (pool {PoolId}).", poolId).Should().Be(1);
    }

    [Fact]
    public async Task A_dial_without_a_bearer_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), bearer: null);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_dial_without_a_bearer_logs_one_warning_that_names_the_pool()
    {
        var logs = new CapturedLogEvents();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs)));
        var poolId = NewPoolId();

        await FailureOfAsync(host, poolId, bearer: null);

        logs.Count(LogEventLevel.Warning, "No pool gateway credential was presented for '{PoolId}'.", poolId).Should().Be(1);
    }

    [Fact]
    public async Task A_token_that_matches_no_pool_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), PoolTokens.Generate().Raw);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_token_that_does_not_parse_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), "not-a-pool-token");

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task The_token_of_another_pool_is_refused_with_401()
    {
        var garage = NewPoolId();
        var orchard = NewPoolId();
        await InsertPoolAsync(factory, garage);
        var orchardToken = await InsertPoolAsync(factory, orchard);

        var failure = await FailureOfAsync(factory, garage, orchardToken);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task An_accepted_dial_runs_the_handshake_and_the_pool_is_published()
    {
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(factory, poolId);
        var minted = Guid.NewGuid();

        await using var dial = await DialAsync(factory, poolId, token, minted);

        dial.Ack.Accepted.Should().BeTrue();
        var replica = await factory.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
        replica.PoolId.Should().Be(poolId);
        replica.ReplicaId.Value.Should().Be(minted);
    }

    [Fact]
    public async Task No_log_line_of_a_refused_and_an_accepted_dial_holds_the_token_or_its_hash()
    {
        var logs = new CapturedLogEvents();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs)));
        var garage = NewPoolId();
        var orchard = NewPoolId();
        var garageToken = await InsertPoolAsync(host, garage);
        var orchardToken = await InsertPoolAsync(host, orchard);
        var unknownToken = PoolTokens.Generate().Raw;

        await FailureOfAsync(host, garage, bearer: null);
        await FailureOfAsync(host, garage, unknownToken);
        await FailureOfAsync(host, garage, orchardToken);
        await using var dial = await DialAsync(host, garage, garageToken);

        dial.Ack.Accepted.Should().BeTrue();
        var events = logs.Events;
        foreach (var secret in new[] { garageToken, orchardToken, unknownToken })
        {
            events.Any(entry => entry.Text.Contains(secret, StringComparison.Ordinal)).Should().BeFalse("no log event holds a token");
            events.Any(entry => entry.Text.Contains(PoolTokens.Hash(secret), StringComparison.Ordinal)).Should().BeFalse("no log event holds the hash of a token");
        }

        var capturedAnything = events.Count > 0;
        var capturedUnknown = logs.Count(LogEventLevel.Warning, "A pool gateway credential for '{PoolId}' is not valid.", garage) == 1;
        var capturedAnotherPool = logs.Count(LogEventLevel.Warning, "The pool gateway credential presented for '{PoolId}' belongs to another pool, '{OwnerPoolId}'.", garage, orchard) == 1;
        capturedAnything.Should().BeTrue("the sink received the host's events");
        capturedUnknown.Should().BeTrue("the refusal of an unknown credential was logged and captured");
        capturedAnotherPool.Should().BeTrue("the refusal of another pool's credential was logged and captured");
    }

    [Fact]
    public async Task A_backend_stop_ends_the_pool_s_socket_and_the_host_stops_without_waiting_for_it()
    {
        var host = factory.WithWebHostBuilder(_ => { });
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(host, poolId);
        await using var dial = await DialAsync(host, poolId, token);
        var stream = dial.Stream;
        dial.Ack.Accepted.Should().BeTrue();
        var shutdownSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        session.Handle(
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolShutdown,
            PoolProtocolJson.Default.PoolEmpty,
            (_, _, _) =>
            {
                shutdownSeen.TrySetResult();
                return Task.FromResult(new PoolEmpty());
            });
        var run = session.RunAsync(CancellationToken.None);
        await host.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);

        var stopped = host.DisposeAsync().AsTask();
        await shutdownSeen.Task.WaitAsync(HangGuard);
        var end = await run.WaitAsync(HangGuard);
        await stopped.WaitAsync(HangGuard);

        end.Should().Be(PoolSessionEnd.PeerClosed);
    }

    private static async Task<string> InsertPoolAsync(WebApplicationFactory<Program> host, string poolId)
    {
        var token = PoolTokens.Generate();
        using var scope = host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        database.PluginPools.Add(new PluginPool(poolId, poolId, token.Hash, DateTimeOffset.UtcNow));
        await database.SaveChangesAsync();
        return token.Raw;
    }
}
