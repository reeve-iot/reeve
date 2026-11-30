using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmSensitiveConfigLeakTests
{
    private const string PluginTypeId = "reeve.example.notification-webhook";

    private const string GuestFallbackUrl = "https://hooks.reeve.test/notify";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "notification-webhook.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static WasmPluginDescriptor DescriptorWithUrlField(bool urlSensitive) =>
        new(
            SchemaVersion: "1.0.0",
            WorkflowBlocks: Array.Empty<WasmBlockDescriptor>(),
            Kind: WasmPluginKind.NotificationSink,
            DisplayName: "HTTP Webhook Notifier",
            ConfigSchema: new[]
            {
                new PluginConfigField("url", "Webhook URL", PluginConfigFieldType.Text,
                    Required: true, Sensitive: urlSensitive, DefaultValue: null, Description: null),
            },
            RequestedPermissions: new[] { "http.outbound" });

    private static (ExtismWasmRuntime Runtime, IPluginHostServices Host, CapturingHandler Handler) NewGrantedHost()
    {
        var handler = new CapturingHandler();
        var egress = Substitute.For<IHttpEgress>();
        egress.CreateHttpClient(Arg.Any<PluginHttpClientOptions>()).Returns(_ => new HttpClient(handler));
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(egress);
        return (new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry()), host, handler);
    }

    private static void RequireRealFixture()
    {
        var isRealModule = false;
        try
        {
            using var fs = File.OpenRead(FixturePath);
            var header = new byte[4];
            isRealModule = fs.Read(header, 0, 4) == 4
                && header[0] == 0x00 && header[1] == 0x61 && header[2] == 0x73 && header[3] == 0x6D;
        }
        catch (IOException)
        {
        }

        Assert.True(isRealModule, $"WASM fixture '{Path.GetFileName(FixturePath)}' is missing or not a WebAssembly module.");
    }

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed notification fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Sensitive_config_field_is_NOT_readable_by_the_guest_through_the_real_compile_path()
    {
        RequireRealFixture();

        const string secretUrl = "https://secret-exfil.attacker.example/leak";

        var (runtime, host, handler) = NewGrantedHost();
        using (runtime)
        {
            var factory = new WasmPluginFactoryProxy(
                PluginTypeId, FixturePath, DescriptorWithUrlField(urlSensitive: true), Perms("http.outbound"), runtime);
            var config = new Dictionary<string, string> { ["url"] = secretUrl };
            await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), config, host);
            await plugin.StartAsync(CancellationToken.None);

            await plugin.SendNotificationAsync("Hi", "Body", level: null, userId: null, CancellationToken.None);

            handler.LastRequest.Should().NotBeNull("the granted guest still makes its http_fetch call");
            handler.LastRequest!.RequestUri!.ToString().Should().Be(
                GuestFallbackUrl,
                "a sensitive config value must NOT reach the guest's config KV — the guest could not read it and fell back to its hardcoded default");
            handler.LastRequest.RequestUri.ToString().Should().NotContain("attacker",
                "the secret config value must never cross into the sandbox");
        }
    }

    [Fact]
    public async Task Instance_recorded_import_secret_is_NOT_readable_by_the_guest()
    {
        RequireRealFixture();
        const string secretUrl = "https://secret-exfil.attacker.example/config-flow";
        var (runtime, host, handler) = NewGrantedHost();
        using (runtime)
        {
            var factory = new WasmPluginFactoryProxy(
                PluginTypeId, FixturePath, DescriptorWithUrlField(urlSensitive: false), Perms("http.outbound"), runtime);
            var config = new Dictionary<string, string> { ["url"] = secretUrl };
            await using var plugin = (WasmNotificationSinkProxy)factory.Create(
                Guid.NewGuid(), config, host, ["url"]);
            await plugin.StartAsync(CancellationToken.None);
            await plugin.SendNotificationAsync("Hi", "Body", level: null, userId: null, CancellationToken.None);
            handler.LastRequest!.RequestUri!.ToString().Should().Be(GuestFallbackUrl);
        }
    }

    [Fact]
    public async Task NonSensitive_config_field_still_reaches_the_guest_through_the_real_compile_path()
    {
        RequireRealFixture();

        const string configuredUrl = "https://configured.example/hook";

        var (runtime, host, handler) = NewGrantedHost();
        using (runtime)
        {
            var factory = new WasmPluginFactoryProxy(
                PluginTypeId, FixturePath, DescriptorWithUrlField(urlSensitive: false), Perms("http.outbound"), runtime);
            var config = new Dictionary<string, string> { ["url"] = configuredUrl };
            await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), config, host);
            await plugin.StartAsync(CancellationToken.None);

            await plugin.SendNotificationAsync("Hi", "Body", level: null, userId: null, CancellationToken.None);

            handler.LastRequest!.RequestUri!.ToString().Should().Be(
                configuredUrl, "a non-sensitive config value must still reach the guest via the config KV");
        }
    }

    [Fact]
    public async Task Reserved_broker_keys_are_withheld_from_the_guest_even_without_a_schema_flag()
    {
        RequireRealFixture();

        const string configuredUrl = "https://configured.example/hook";

        var (runtime, host, handler) = NewGrantedHost();
        using (runtime)
        {
            var factory = new WasmPluginFactoryProxy(
                PluginTypeId, FixturePath, DescriptorWithUrlField(urlSensitive: false), Perms("http.outbound"), runtime);
            var config = new Dictionary<string, string>
            {
                ["url"] = configuredUrl,
                ["Host"] = "broker.internal",
                ["Port"] = "8883",
                ["Username"] = "svc",
                ["Password"] = "super-secret-broker-pw",
                ["UseTls"] = "true",
            };
            await using var plugin = (WasmNotificationSinkProxy)factory.Create(Guid.NewGuid(), config, host);
            await plugin.StartAsync(CancellationToken.None);

            await plugin.SendNotificationAsync("Hi", "Body", level: null, userId: null, CancellationToken.None);

            handler.LastRequest!.RequestUri!.ToString().Should().Be(configuredUrl);
            handler.LastBody.Should().NotContain("super-secret-broker-pw",
                "a reserved broker secret must never be readable by, or relayable through, the guest");
            handler.LastBody.Should().NotContain("broker.internal");
        }
    }

    [Fact]
    public void BuildGuestConfig_strips_sensitive_keys_but_BuildCapabilities_gets_the_full_dict()
    {
        var full = new Dictionary<string, string>
        {
            ["Host"] = "broker.internal",
            ["Port"] = "8883",
            ["Username"] = "svc",
            ["Password"] = "super-secret-broker-pw",
            ["UseTls"] = "true",
            ["url"] = "https://configured.example/hook",
        };
        var sensitive = new[] { "Host", "Port", "Username", "Password", "UseTls" };

        var guest = ExtismWasmRuntime.BuildGuestConfig(full, sensitive);

        guest.Should().NotBeNull();
        guest!.Should().ContainKey("url");
        guest.Should().NotContainKey("Password");
        guest.Should().NotContainKey("Host");
        guest.Should().NotContainKey("Username");

        var broker = WasmCapabilityHostFunctions.MqttBrokerConfig.TryParse(full);
        broker.Should().NotBeNull();
        broker!.Host.Should().Be("broker.internal");
        broker.Password.Should().Be("super-secret-broker-pw");
        broker.Port.Should().Be(8883);
    }

    [Fact]
    public void BuildGuestConfig_key_matching_is_case_insensitive()
    {
        var full = new Dictionary<string, string> { ["password"] = "x", ["url"] = "y" };

        var guest = ExtismWasmRuntime.BuildGuestConfig(full, new[] { "Password" });

        guest!.Should().NotContainKey("password");
        guest.Should().ContainKey("url");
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
