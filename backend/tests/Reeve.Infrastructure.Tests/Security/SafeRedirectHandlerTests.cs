using System.Net;
using AwesomeAssertions;
using Reeve.Egress;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SafeRedirectHandlerTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return resp;
    }

    private sealed class CapturingRecorder : IBlockedEgressRecorder
    {
        public List<BlockedEgressSignal> Signals { get; } = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private static RedirectDestinationPolicy OnlyGitLab() =>
        new(uri => uri.Host == "gitlab.example.com", "the target host is not on Repositories:AllowedHosts.");

    [Theory]
    [InlineData("https://other.test/asset", true)]
    [InlineData("https://gitlab.example.com/asset", false)]
    public async Task A_redirect_the_destination_policy_refuses_fails_by_name_and_reaches_the_block_log(string secondHop, bool refused)
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/start" => Redirect("/next"),
            "/next" => Redirect(secondHop),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        });
        var recorder = new CapturingRecorder();
        using var client = new HttpClient(new EgressAttributionHandler("core:blueprints", recorder, new OpenEgressAlerts())
        {
            InnerHandler = new SafeRedirectHandler { InnerHandler = stub },
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/start");
        request.Options.Set(SafeRedirectHandler.DestinationPolicyKey, OnlyGitLab());

        var send = () => client.SendAsync(request);

        if (refused)
        {
            var thrown = await send.Should().ThrowAsync<RedirectRefusedException>();
            thrown.Which.Target.Should().Be(new Uri(secondHop));
            recorder.Signals.Should().ContainSingle().Which.Should().Match<BlockedEgressSignal>(s =>
                s.Host == "other.test" && s.Port == 443 && s.Reason == RedirectRefusedException.ReasonCode
                && s.Subsystem == "core:blueprints");
            stub.Requests.Select(r => r.RequestUri!.AbsoluteUri).Should().Equal(
                "https://gitlab.example.com/start", "https://gitlab.example.com/next");
        }
        else
        {
            (await send()).StatusCode.Should().Be(HttpStatusCode.OK);
            recorder.Signals.Should().BeEmpty();
            stub.Requests.Should().HaveCount(3);
        }
    }

    [Theory]
    [InlineData("https://gitlab.example.com/blob", true)]
    [InlineData("https://gitlab.example.com:8443/blob", false)]
    [InlineData("https://cdn.example.com/blob", false)]
    public async Task A_bearer_token_follows_a_redirect_only_on_the_same_authority(string target, bool kept)
    {
        var stub = new StubHandler(req => req.RequestUri!.AbsolutePath == "/asset"
            ? Redirect(target)
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/asset");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);

        stub.Requests.Should().HaveCount(2);
        (stub.Requests[1].Headers.Authorization is not null).Should().Be(kept);
    }

    [Fact]
    public async Task Drops_PRIVATE_TOKEN_on_cross_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Host == "gitlab.example.com"
                ? Redirect("https://cdn.attacker.test/blob")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/asset");
        request.Headers.Add("PRIVATE-TOKEN", "glpat-secret");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].RequestUri!.Host.Should().Be("cdn.attacker.test");
        stub.Requests[1].Headers.Contains("PRIVATE-TOKEN").Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_PRIVATE_TOKEN_on_same_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/acme/repo/-/releases/v1/downloads/asset"
                ? Redirect("https://gitlab.example.com/acme/repo/-/package_files/1/download")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/acme/repo/-/releases/v1/downloads/asset");
        request.Headers.Add("PRIVATE-TOKEN", "glpat-secret");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be("glpat-secret");
    }

    [Fact]
    public async Task Does_not_follow_redirects_for_non_get()
    {
        var stub = new StubHandler(_ => Redirect("https://other.test/x"));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://gitlab.example.com/asset"));

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        stub.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task An_https_to_http_downgrade_is_handed_back_unfollowed()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Scheme == "https"
                ? Redirect("http://gitlab.example.com/asset")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/asset");
        request.Headers.Add("PRIVATE-TOKEN", "glpat-secret");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        stub.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task An_http_to_https_upgrade_is_followed()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Scheme == "http"
                ? Redirect("https://gitlab.example.com/asset")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        var response = await client.GetAsync("http://gitlab.example.com/asset");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        stub.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Keeps_PRIVATE_TOKEN_on_relative_same_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/acme/repo/-/raw/main/asset"
                ? Redirect("/acme/repo/-/raw/main/final")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/acme/repo/-/raw/main/asset");
        request.Headers.Add("PRIVATE-TOKEN", "glpat-secret");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].RequestUri.Should().Be(new Uri("https://gitlab.example.com/acme/repo/-/raw/main/final"));
        stub.Requests[1].Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be("glpat-secret");
    }

    [Fact]
    public async Task A_GitHub_release_asset_download_reaches_its_storage_redirect_without_the_token()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Host == "api.github.com"
                ? Redirect("https://objects.githubusercontent.com/github-production-release-asset/1/asset")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/acme/widgets/releases/assets/42");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "ghp-secret");
        request.Headers.Accept.ParseAdd("application/octet-stream");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        stub.Requests.Should().HaveCount(2);
        stub.Requests[0].Headers.Authorization.Should().NotBeNull("the API call itself carries the repository's token");
        stub.Requests[1].RequestUri!.Host.Should().Be("objects.githubusercontent.com");
        stub.Requests[1].Headers.Authorization.Should().BeNull();
        stub.Requests[1].Headers.Accept.Should().ContainSingle(a => a.MediaType == "application/octet-stream");
    }

    [Fact]
    public async Task Drops_arbitrary_custom_credential_header_on_cross_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Host == "api.vendor.test"
                ? Redirect("https://cdn.attacker.test/blob")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.vendor.test/asset");
        request.Headers.Add("X-Api-Key", "sk-secret");
        request.Headers.Add("X-Auth-Token", "tok-secret");
        request.Headers.Add("Cookie", "session=secret");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].RequestUri!.Host.Should().Be("cdn.attacker.test");
        stub.Requests[1].Headers.Contains("X-Api-Key").Should().BeFalse();
        stub.Requests[1].Headers.Contains("X-Auth-Token").Should().BeFalse();
        stub.Requests[1].Headers.Contains("Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task Keeps_safe_content_negotiation_headers_on_cross_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Host == "api.vendor.test"
                ? Redirect("https://cdn.vendor-cdn.test/blob")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.vendor.test/asset");
        request.Headers.Add("Accept-Language", "en-US");
        request.Headers.Add("User-Agent", "Reeve/1.0");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].Headers.GetValues("Accept-Language").Should().ContainSingle().Which.Should().Be("en-US");
        stub.Requests[1].Headers.GetValues("User-Agent").Should().ContainSingle().Which.Should().Be("Reeve/1.0");
    }

    [Fact]
    public async Task Keeps_arbitrary_custom_header_on_same_host_redirect()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.AbsolutePath == "/asset"
                ? Redirect("https://api.vendor.test/asset/final")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.vendor.test/asset");
        request.Headers.Add("X-Api-Key", "sk-secret");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].Headers.GetValues("X-Api-Key").Should().ContainSingle().Which.Should().Be("sk-secret");
    }

    [Theory]
    [InlineData("https://gitlab.example.com/acme/repo/-/raw/main/x", true)]
    [InlineData("https://gitlab.example.com/api/v4/projects/acme%2Frepo/repository/files/x/raw", true)]
    [InlineData("https://gitlab.example.com/attacker/evil/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.com/api/v4/projects/attacker%2Fevil/repository/files/x/raw", false)]
    [InlineData("https://gitlab.example.com/api/v4/projects/42/packages/generic/x", false)]
    [InlineData("https://gitlab.example.com:8443/acme/repo/-/raw/main/x", false)]
    [InlineData("https://gitlab.example.com/users/sign_in", false)]
    public async Task A_GitLab_token_follows_a_same_host_redirect_only_within_its_project(string target, bool kept)
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal)
                ? Redirect(target)
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/api/v4/projects/acme%2Frepo/releases");
        request.Headers.Add("PRIVATE-TOKEN", "glpat-secret");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].Headers.Contains("PRIVATE-TOKEN").Should().Be(kept);
    }

    [Fact]
    public async Task Drops_credentials_on_a_same_host_redirect_to_another_port()
    {
        var stub = new StubHandler(req =>
            req.RequestUri!.Port == 443
                ? Redirect("https://api.vendor.test:8443/asset")
                : new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.vendor.test/asset");
        request.Headers.Add("X-Api-Key", "sk-secret");
        request.Headers.Add("User-Agent", "Reeve/1.0");
        await client.SendAsync(request);

        stub.Requests.Should().HaveCount(2);
        stub.Requests[1].Headers.Contains("X-Api-Key").Should().BeFalse();
        stub.Requests[1].Headers.Contains("User-Agent").Should().BeTrue();
    }

    [Fact]
    public async Task Throws_after_exhausting_the_redirect_limit()
    {
        var stub = new StubHandler(_ => Redirect("https://gitlab.example.com/loop"));
        var client = new HttpClient(new SafeRedirectHandler { InnerHandler = stub });

        var act = () => client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://gitlab.example.com/start"));

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("*redirect*");
    }
}
