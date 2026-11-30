using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmNotificationCapabilityEndToEndTests
{
    private const string PluginTypeId = "reeve.example.notification-webhook";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static async Task<WasmPluginDescriptor> DescribeFixtureAsync(ExtismWasmRuntime runtime)
    {
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        return await runtime.DescribeAsync(probe, CancellationToken.None);
    }

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed notification fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Describe_reports_a_notification_sink_kind()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var descriptor = await DescribeFixtureAsync(runtime);

        descriptor.Kind.Should().Be(WasmPluginKind.NotificationSink);
        descriptor.DisplayName.Should().Be("HTTP Webhook Notifier");
        descriptor.RequestedPermissions.Should().Contain("http.outbound");
        descriptor.ConfigSchema.Should().NotBeNull();
        descriptor.ConfigSchema!.Should().Contain(f => f.Name == "url");
    }

    [Fact]
    public async Task Granted_http_outbound_delivers_the_notification_through_real_libextism()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var handler = new CapturingHandler();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms("http.outbound"), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        await plugin.SendNotificationAsync("Hi", "Body here", level: null, userId: null, CancellationToken.None);

        handler.LastRequest.Should().NotBeNull();
        handler.LastRequest!.Method.Should().Be(HttpMethod.Post);
        handler.LastRequest.RequestUri!.ToString().Should().Be("https://hooks.reeve.test/notify");
        handler.LastBody.Should().Contain("Body here");
        egress.Received().CreateHttpClient(Arg.Is<PluginHttpClientOptions>(o => o.Timeout > TimeSpan.Zero));
    }

    [Fact]
    public async Task Per_instance_config_reaches_the_guest_and_redirects_delivery()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var handler = new CapturingHandler();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms("http.outbound"), runtime);
        var config = new Dictionary<string, string> { ["url"] = "https://configured.example/hook" };
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), config, host);
        await plugin.StartAsync(CancellationToken.None);

        await plugin.SendNotificationAsync("Hi", "Body", level: null, userId: null, CancellationToken.None);

        handler.LastRequest!.RequestUri!.ToString().Should().Be("https://configured.example/hook");
    }

    [Fact]
    public async Task Ungranted_http_outbound_is_denied_at_the_boundary()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns((IHttpEgress?)null);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var act = () => plugin.SendNotificationAsync("Hi", "Body");

        var ex = (await act.Should().ThrowAsync<WasmInvocationException>()).Which;
        ex.Message.Should().Contain("http.outbound");
    }

    [Fact]
    public async Task TestNotification_reports_a_successful_channel_when_granted()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(new CapturingHandler()));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);

        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms("http.outbound"), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var results = await plugin.TestNotificationAsync("t", "m");

        results.Should().ContainSingle(r => r.Success);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
            {
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
