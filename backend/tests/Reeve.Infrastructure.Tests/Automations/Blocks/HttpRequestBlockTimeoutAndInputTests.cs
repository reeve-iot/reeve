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

public sealed class HttpRequestBlockTimeoutAndInputTests
{
    private static SsrfGuard CreateGuard(SsrfGuardOptions? options = null) =>
        new(Options.Create(options ?? new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);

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

    private sealed class HttpCapture
    {
        public Uri? RequestUri { get; set; }
        public bool HadContent { get; set; }
        public string? Body { get; set; }
    }

    private static (IHttpClientFactory factory, HttpClient client, HttpCapture capture) CreateCapturingFactory()
    {
        var capture = new HttpCapture();
        var handler = new ConfigurableHttpMessageHandler(async req =>
        {
            capture.RequestUri = req.RequestUri;
            capture.HadContent = req.Content is not null;
            capture.Body = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(capture.Body ?? "") };
        });
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        return (factory, client, capture);
    }

    [Fact]
    public async Task TimeoutSeconds_is_the_deadline_the_request_is_actually_held_to()
    {
        const long timeoutSeconds = 0;
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(new HttpClient(new NeverAnsweringHandler()));

        var result = await new SsrfGuardedHttpRequestBlock().ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "GET",
                ["TimeoutSeconds"] = timeoutSeconds
            },
            CreateContext(factory),
            CancellationToken.None);

        result["Body"].Should().Be("Request timed out.");
        result["Success"].Should().Be(false);
    }

    [Fact]
    public async Task TimeoutSeconds_absent_leaves_a_prompt_request_alone()
    {
        var factory = FactoryFor(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("answered") }));

        var result = await new SsrfGuardedHttpRequestBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = "https://example.com/api", ["Method"] = "GET" },
            CreateContext(factory),
            CancellationToken.None);

        result["Success"].Should().Be(true);
        result["Body"].Should().Be("answered");
    }

    private static IHttpClientFactory FactoryFor(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(new HttpClient(new ConfigurableHttpMessageHandler(handler)));
        return factory;
    }

    private sealed class NeverAnsweringHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_non_text_Body_is_refused_and_no_request_is_sent()
    {
        var (factory, _client, capture) = CreateCapturingFactory();
        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = "https://example.com/api",
                ["Method"] = "POST",
                ["Body"] = 4242
            },
            CreateContext(factory),
            CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("Body");
        capture.HadContent.Should().BeFalse();
    }

    [Fact]
    public async Task A_non_text_Url_is_refused_and_no_request_is_sent()
    {
        var (factory, _client, capture) = CreateCapturingFactory();
        var block = new SsrfGuardedHttpRequestBlock();

        var act = async () => await block.ExecuteAsync(
            new Dictionary<string, object?>
            {
                ["Url"] = new UrlLike("https://example.com/from-tostring"),
                ["Method"] = "GET"
            },
            CreateContext(factory),
            CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain("Url");
        capture.RequestUri.Should().BeNull();
    }

    private sealed class UrlLike(string value)
    {
        private readonly string _value = value;
        public override string ToString() => _value;
    }
}
