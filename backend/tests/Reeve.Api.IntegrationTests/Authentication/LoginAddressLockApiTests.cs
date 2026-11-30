using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class LoginAddressLockApiTests : IDisposable
{
    private const string PeerHeader = "X-Test-Peer";
    private const string TrustedProxy = "10.0.0.5";
    private const int MaxAttempts = 3;
    private const string Password = "Correct!Horse9";

    private readonly ReeveApiFactory factory;
    private readonly WebApplicationFactory<Program> host;
    private readonly WebApplicationFactory<Program> otherReplica;
    private readonly string keyPrefix = $"lock{Guid.NewGuid():N}";
    private readonly string userName = $"lock-{Guid.NewGuid():N}"[..20];

    public LoginAddressLockApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, Password).GetAwaiter().GetResult();
        host = Replica();
        otherReplica = Replica();
    }

    private WebApplicationFactory<Program> Replica(string? trustedNetworks = null) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("RateLimiting:KeyPrefix", keyPrefix);
        builder.UseSetting("RateLimiting:Auth:PermitLimit", "1000");
        builder.UseSetting("ForwardedHeaders:Enabled", "true");
        builder.UseSetting(trustedNetworks is null ? "ForwardedHeaders:KnownProxies:0" : "ForwardedHeaders:TrustedNetworks", trustedNetworks ?? TrustedProxy);
        builder.UseSetting("Auth:Lockout:MaxAttempts", MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, PeerAddressFromHeader>());
    });

    public void Dispose()
    {
        host.Dispose();
        otherReplica.Dispose();
    }

    private Task<HttpResponseMessage> LoginAsync(string password, string peer, string? forwardedFor = null) =>
        LoginAsync(host, password, peer, forwardedFor);

    private async Task<HttpResponseMessage> LoginAsync(WebApplicationFactory<Program> replica, string password, string peer, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest(userName, password) { BindingVerifier = "verifier" }),
        };
        request.Headers.Add(PeerHeader, peer);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        return await replica.CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task Failures_on_one_replica_block_the_address_on_the_other_and_never_the_account()
    {
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync(i % 2 == 0 ? host : otherReplica, "Wrong!Horse9", "198.51.100.9")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var blockedOnOther = await LoginAsync(otherReplica, Password, "198.51.100.9");
        using var elsewhereOnOther = await LoginAsync(otherReplica, Password, "198.51.100.10");

        blockedOnOther.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        elsewhereOnOther.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Wrong_passwords_block_the_address_with_429_and_the_account_signs_in_from_another()
    {
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync("Wrong!Horse9", "198.51.100.9")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var blocked = await LoginAsync(Password, "198.51.100.9");
        using var elsewhere = await LoginAsync(Password, "198.51.100.10");

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        blocked.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero);
        elsewhere.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_forwarded_address_from_an_untrusted_peer_does_not_change_what_is_counted()
    {
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync("Wrong!Horse9", "198.51.100.9", $"192.0.2.{i + 1}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var response = await LoginAsync(Password, "198.51.100.9", "192.0.2.200");

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_the_forwarded_client_is_counted_not_the_proxy()
    {
        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync("Wrong!Horse9", TrustedProxy, "203.0.113.7")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var blocked = await LoginAsync(Password, TrustedProxy, "203.0.113.7");
        using var neighbour = await LoginAsync(Password, TrustedProxy, "203.0.113.8");

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        neighbour.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_no_trust_list_an_ingress_on_a_private_network_has_its_clients_counted()
    {
        using var defaults = Replica(trustedNetworks: "");

        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync(defaults, "Wrong!Horse9", "10.42.0.17", "203.0.113.7")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var blocked = await LoginAsync(defaults, Password, "10.42.0.17", "203.0.113.7");
        using var neighbour = await LoginAsync(defaults, Password, "10.42.0.17", "203.0.113.8");

        blocked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        neighbour.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Configured_trusted_networks_replace_the_default_trust()
    {
        using var narrowed = Replica(trustedNetworks: "192.0.2.0/24");

        for (var i = 0; i < MaxAttempts; i++)
        {
            (await LoginAsync(narrowed, "Wrong!Horse9", "10.42.0.17", $"203.0.113.{i + 1}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var fromDefaultRange = await LoginAsync(narrowed, Password, "10.42.0.17", "203.0.113.200");
        using var viaTrusted = await LoginAsync(narrowed, Password, "192.0.2.10", "203.0.113.200");

        fromDefaultRange.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        viaTrusted.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed class PeerAddressFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[PeerHeader].ToString(), out var peer))
                {
                    context.Connection.RemoteIpAddress = peer;
                }

                await nextMiddleware(context);
            });
            next(app);
        };
    }
}
