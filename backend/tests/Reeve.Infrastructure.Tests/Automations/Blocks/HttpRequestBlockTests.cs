using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Security;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class HttpRequestBlockTests
{
    private static SsrfGuard CreateGuard(Reeve.Infrastructure.Tests.Security.TestAllowlist? allowlist = null) =>
        Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.GuardWith(allowlist ?? new Reeve.Infrastructure.Tests.Security.TestAllowlist());

    private static WorkflowBlockContext CreateContext(IHttpClientFactory factory, SsrfGuard? guard = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(factory);
        services.AddSingleton(guard ?? CreateGuard());
        var provider = services.BuildServiceProvider();

        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<ILogger>(),
            Services = provider
        };
    }

    private static IHttpClientFactory CreateFactory(HttpResponseMessage response)
    {
        var handler = new ConfigurableHttpMessageHandler(_ => Task.FromResult(response));
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        return factory;
    }

    [Fact]
    public async Task ExecuteAsync_returns_success_on_200_response()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true}")
        };
        var factory = CreateFactory(response);
        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://example.com/api", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(true);
        result["StatusCode"].Should().Be(200);
        result["Body"].Should().Be("{\"ok\":true}");
    }

    [Fact]
    public async Task ExecuteAsync_returns_success_false_on_4xx_response()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("Not Found")
        };
        var factory = CreateFactory(response);
        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://example.com/missing", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(404);
    }

    [Fact]
    public async Task ExecuteAsync_returns_success_false_on_network_error()
    {
        var handler = new ConfigurableHttpMessageHandler(_ => throw new HttpRequestException("Connection refused"));
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://unreachable.local", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0);
        ((string?)result["Body"]).Should().Contain("Connection refused");
    }

    [Fact]
    public async Task ExecuteAsync_sends_post_with_body()
    {
        HttpMethod? capturedMethod = null;
        string? capturedBody = null;

        var handler = new ConfigurableHttpMessageHandler(async req =>
        {
            capturedMethod = req.Method;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("") };
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "POST",
                ["Body"] = "{\"name\":\"test\"}"
            },
            CreateContext(factory),
            CancellationToken.None);

        capturedMethod.Should().Be(HttpMethod.Post);
        capturedBody.Should().Be("{\"name\":\"test\"}");
    }

    [Fact]
    public async Task ExecuteAsync_sends_custom_headers()
    {
        HttpRequestMessage? captured = null;
        var handler = new ConfigurableHttpMessageHandler(req =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("")
            });
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "GET",
                ["Headers"] = new Dictionary<string, string> { ["X-Api-Key"] = "secret123" }
            },
            CreateContext(factory),
            CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.Headers.Contains("X-Api-Key").Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_refuses_headers_as_json_text()
    {
        HttpRequestMessage? captured = null;
        var handler = new ConfigurableHttpMessageHandler(req =>
        {
            captured = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("")
            });
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "GET",
                ["Headers"] = "{\"Authorization\":\"Bearer token\"}"
            },
            CreateContext(factory),
            CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Headers*");
        captured.Should().BeNull("a node that fails on its headers sends nothing");
    }

    [Fact]
    public async Task ExecuteAsync_returns_success_false_on_timeout()
    {
        var handler = new ConfigurableHttpMessageHandler(_ =>
            throw new OperationCanceledException("Simulated timeout"));

        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/slow",
                ["Method"] = "GET",
                ["TimeoutSeconds"] = 1L
            },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["Body"].Should().Be("Request timed out.");
    }

    [Fact]
    public async Task ExecuteAsync_throws_when_url_missing()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>(),
            CreateContext(factory),
            CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Url*");
    }

    [Fact]
    public async Task ExecuteAsync_returns_success_false_on_invalid_url_format()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        var client = new HttpClient(new ConfigurableHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "not a valid url!@#$", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0);
        ((string?)result["Body"]).Should().Contain("Invalid URL");
    }

    [Fact]
    public async Task ExecuteAsync_blocks_non_http_scheme_at_the_url_boundary()
    {
        var factory = CreateFactory(new HttpResponseMessage(HttpStatusCode.OK));
        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "file:///etc/passwd", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0);
        ((string?)result["Body"]).Should().Contain("blocked");
    }

    [Fact]
    public async Task ExecuteAsync_blocks_url_with_embedded_credentials()
    {
        var factory = CreateFactory(new HttpResponseMessage(HttpStatusCode.OK));
        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://user:pass@example.com/api", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        ((string?)result["Body"]).Should().Contain("blocked");
    }

    [Fact]
    public async Task ExecuteAsync_throws_blocked_when_throwOnFailure_and_url_is_off_allowlist()
    {
        var guard = CreateGuard(new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = ["allowed.example.com"] });
        var factory = CreateFactory(new HttpResponseMessage(HttpStatusCode.OK));
        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://evil.example.com/api",
                ["Method"] = "GET",
                ["ThrowOnFailure"] = true
            },
            CreateContext(factory, guard),
            CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("blocked");
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    public async Task ExecuteAsync_blocks_private_and_metadata_ips_at_connect_time(string ssrfUrl)
    {
        var guard = CreateGuard();
        using var handler = guard.CreateGuardedHandler(
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), allowAutoRedirect: false);
        using var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = ssrfUrl, ["Method"] = "GET", ["TimeoutSeconds"] = 2L },
            CreateContext(factory, guard),
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0);
    }

    [Fact]
    public async Task GuardedHandler_used_by_workflow_client_blocks_loopback_directly()
    {
        var guard = CreateGuard();
        guard.IsBlockedAddress(IPAddress.Loopback).Should().BeTrue();
        guard.IsBlockedAddress(IPAddress.Parse("169.254.169.254")).Should().BeTrue();
        guard.IsBlockedAddress(IPAddress.Parse("93.184.216.34")).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_sends_body_with_parameterized_content_type()
    {
        HttpRequestMessage? captured = null;
        string? capturedContentType = null;
        var handler = new ConfigurableHttpMessageHandler(req =>
        {
            captured = req;
            capturedContentType = req.Content?.Headers.ContentType?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("")
            });
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "POST",
                ["Body"] = "{\"name\":\"test\"}",
                ["Headers"] = new Dictionary<string, string> { ["Content-Type"] = "application/json; charset=utf-8" }
            },
            CreateContext(factory),
            CancellationToken.None);

        await act.Should().NotThrowAsync();

        captured.Should().NotBeNull();
        capturedContentType.Should().Be("application/json; charset=utf-8");
    }

    [Fact]
    public async Task ExecuteAsync_fails_the_node_for_a_malformed_content_type()
    {
        string? capturedContentType = null;
        var handler = new ConfigurableHttpMessageHandler(req =>
        {
            capturedContentType = req.Content?.Headers.ContentType?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("")
            });
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);

        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "POST",
                ["Body"] = "{\"name\":\"test\"}",
                ["Headers"] = new Dictionary<string, string> { ["Content-Type"] = "totally not a media type ;;;" }
            },
            CreateContext(factory),
            CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*Content-Type*");
        capturedContentType.Should().BeNull("a node that fails on its headers sends nothing");
    }
}

internal sealed class ConfigurableHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => handler(request);
}
