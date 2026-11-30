using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfGuardFirstPartyHostTests
{
    private static SsrfGuard Guard(RepositoryHostPolicy policy) =>
        new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None, policy);

    private static RepositoryHostPolicy Policy(params string[] plainHttpRegistries) =>
        new(Options.Create(new RepositoryHostPolicyOptions { PlainHttpRegistries = plainHttpRegistries }));

    [Fact]
    public void First_party_seeded_hosts_are_host_allowed_without_operator_config()
    {
        var guard = Guard(Policy());

        guard.IsHostAllowed("raw.githubusercontent.com").Should().BeTrue("the seeded Reeve Official Index host is first-party");
        guard.IsHostAllowed("ghcr.io").Should().BeTrue("the first-party OCI registry host is exempt");

        guard.IsHostAllowed("evil.example.com").Should().BeFalse();
    }

    [Fact]
    public void A_configured_plain_http_registry_is_exempt_by_its_host_part()
    {
        var guard = Guard(Policy("myreg.local:5000"));

        guard.IsHostAllowed("myreg.local").Should().BeTrue("a configured plainHttp registry host is first-party egress");
        guard.IsHostAllowed("otherreg.local").Should().BeFalse();
    }

    [Fact]
    public void First_party_host_resolving_to_a_private_ip_is_not_connect_blocked_for_framework_clients()
    {
        var guard = Guard(Policy());

        var operatorHostEscape = guard.IsHostAllowed("ghcr.io");
        guard.IsConnectBlocked(IPAddress.Parse("10.1.2.3"), operatorHostEscape)
            .Should().BeFalse("a first-party registry resolving to a private IP is exempt out of the box");

        var noEscape = guard.IsHostAllowed("evil.example.com");
        guard.IsConnectBlocked(IPAddress.Parse("10.1.2.3"), noEscape)
            .Should().BeTrue("a third-party host resolving to a private IP is still blocked");
    }

    [Fact]
    public async Task Framework_client_reaches_a_first_party_host_that_resolves_to_loopback()
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var guard = Guard(Policy("localhost"));
            using var handler = guard.CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
                allowAutoRedirect: false);
            using var http = new HttpClient(handler);

            var resp = await http.GetAsync($"http://localhost:{port}/");

            resp.StatusCode.Should().Be(HttpStatusCode.OK, "the first-party host is exempt from the private-IP block");
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Framework_client_is_still_blocked_from_a_non_first_party_loopback_host()
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var guard = Guard(Policy());
            using var handler = guard.CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
                allowAutoRedirect: false);
            using var http = new HttpClient(handler);

            Func<Task> act = () => http.GetAsync($"http://localhost:{port}/");

            var ex = (await act.Should().ThrowAsync<Exception>()).Which;
            ex.ToString().Should().Contain("blocked by the SSRF egress guard");
        }
        finally { listener.Stop(); }
    }

    private static (TcpListener Listener, int Port) StartLoopbackHttp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buf = new byte[2048];
                await stream.ReadAsync(buf);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                await stream.FlushAsync();
            }
            catch { }
        });
        return (listener, port);
    }
}
