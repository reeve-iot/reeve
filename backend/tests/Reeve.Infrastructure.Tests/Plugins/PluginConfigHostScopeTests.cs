using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.PluginAbstractions.Repairs;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginConfigHostScopeTests
{
    private const string OnvifToken = "config:OnvifHost:host";
    private const string BrokerToken = "config:BrokerUrl:url";

    [Fact]
    public async Task Each_instance_reaches_only_the_host_typed_into_its_own_config()
    {
        var (factory, wiring) = Build(OnvifToken);

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.20" }));
        var first = wiring.Last!;
        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.21:8899" }));
        var second = wiring.Last!;

        first.Admits("192.168.1.20", 80).Should().BeTrue();
        first.Admits("192.168.1.21", 8899).Should().BeFalse("the other camera's address is not this instance's");
        second.Admits("192.168.1.21", 8899).Should().BeTrue();
        second.Admits("192.168.1.21", 80).Should().BeFalse("the owner named only port 8899");
        second.Admits("192.168.1.20", 80).Should().BeFalse("the other camera's address is not this instance's");
        first.Entries.Should().ContainSingle(entry => entry.Origin == PluginEgressEntryOrigin.OwnerTyped);
        second.Entries.Should().ContainSingle(entry => entry.Origin == PluginEgressEntryOrigin.OwnerTyped);
    }

    [Fact]
    public async Task A_rebuild_after_a_config_change_reaches_the_new_host_and_no_longer_the_old_one()
    {
        var (factory, wiring) = Build(OnvifToken);
        var instanceId = Guid.NewGuid();

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.20" }, instanceId: instanceId));
        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.22" }, instanceId: instanceId));

        wiring.Last!.Admits("192.168.1.22", 80).Should().BeTrue();
        wiring.Last!.Admits("192.168.1.20", 80).Should().BeFalse();
    }

    [Fact]
    public async Task A_config_token_the_owner_has_not_granted_adds_no_host()
    {
        var (factory, wiring) = BuildGranting(["api.example.com"], OnvifToken);

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.20" }));

        wiring.Last!.Admits("192.168.1.20", 80).Should().BeFalse();
        wiring.Last!.Admits("api.example.com", 443).Should().BeTrue();
    }

    [Theory]
    [InlineData(PluginHostServicesFlow.ConfigFlow)]
    [InlineData(PluginHostServicesFlow.Repair)]
    public async Task Only_a_running_instance_resolves_its_config(PluginHostServicesFlow flow)
    {
        var (factory, wiring) = Build(OnvifToken);
        var issues = Substitute.For<IPluginIssueRegistry>();

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "192.168.1.20" }, issues: issues) with { Flow = flow });

        wiring.Last!.Admits("192.168.1.20", 80).Should().BeFalse();
        issues.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_stored_value_starts_without_its_host_and_raises_a_repair_issue_without_the_value()
    {
        var (factory, wiring) = Build(OnvifToken, BrokerToken);
        var issues = Substitute.For<IPluginIssueRegistry>();
        var log = new LevelLog<object>();

        await factory.CreateAsync(Ctx(new()
        {
            ["OnvifHost"] = "http://admin:hunter2@192.168.1.20/onvif",
            ["BrokerUrl"] = "mqtt://broker.local",
        }, issues: issues, logger: log) with
        {
            ConfigSchema = [new PluginConfigField("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, false, false, null, null)],
        });

        wiring.Last!.Admits("192.168.1.20", 80).Should().BeFalse();
        wiring.Last!.Admits("broker.local", 1883).Should().BeTrue("a valid field still resolves");
        await issues.Received(1).RaiseIssueAsync(
            PluginConfigHosts.InvalidIssueCode, IssueSeverity.Warning,
            Arg.Is<string>(message => message.Contains("'ONVIF address'") && !message.Contains("hunter2")),
            Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Is<IReadOnlyDictionary<string, object?>?>(metadata => metadata!.Values.SelectMany(Flatten).Contains("OnvifHost")
                && !metadata.Values.SelectMany(Flatten).Any(v => v.Contains("hunter2"))),
            Arg.Any<CancellationToken>());
        await issues.DidNotReceive().ClearIssueAsync(PluginConfigHosts.InvalidIssueCode, Arg.Any<CancellationToken>());
        log.Entries.Should().NotBeEmpty().And.OnlyContain(entry => !entry.Message.Contains("hunter2"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.20")]
    public async Task A_valid_or_empty_value_clears_the_repair_issue_and_raises_none(string value)
    {
        var (factory, _) = Build(OnvifToken);
        var issues = Substitute.For<IPluginIssueRegistry>();

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = value }, issues: issues));

        await issues.Received(1).ClearIssueAsync(PluginConfigHosts.InvalidIssueCode, Arg.Any<CancellationToken>());
        await issues.DidNotReceiveWithAnyArgs().RaiseIssueAsync(default!, default, default!);
    }

    [Fact]
    public async Task A_plugin_that_no_longer_reads_a_config_field_clears_a_stale_repair_issue_and_raises_none()
    {
        var (factory, _) = Build();
        var issues = Substitute.For<IPluginIssueRegistry>();

        await factory.CreateAsync(Ctx(new() { ["OnvifHost"] = "not a host" }, issues: issues));

        await issues.Received(1).ClearIssueAsync(PluginConfigHosts.InvalidIssueCode, Arg.Any<CancellationToken>());
        await issues.DidNotReceiveWithAnyArgs().RaiseIssueAsync(default!, default, default!);
    }

    [Fact]
    public async Task The_log_names_the_resolved_host_and_never_the_credentials_of_the_url()
    {
        var (factory, _) = Build(BrokerToken);
        var log = new LevelLog<object>();

        await factory.CreateAsync(Ctx(new() { ["BrokerUrl"] = "mqtts://reeve:hunter2@broker.local/?token=abc" }, logger: log));

        log.Entries.Should().Contain(entry => entry.Message.Contains("broker.local:8883"));
        log.Entries.Should().NotBeEmpty().And.OnlyContain(entry => !entry.Message.Contains("hunter2") && !entry.Message.Contains("token=abc"));
    }

    [Theory]
    [InlineData("http://192.168.1.20:8899/onvif/device_service", true)]
    [InlineData("http://192.168.1.20:8080/onvif/device_service", false)]
    [InlineData("http://192.168.1.20/onvif/device_service", false)]
    [InlineData("http://192.168.1.21:8899/onvif/device_service", false)]
    public async Task The_http_allowlist_admits_only_the_owner_typed_host_and_port(string url, bool admitted)
    {
        var inner = new CountingHandler();
        var handler = new PluginEgressAllowlistHandler(OwnerScope("192.168.1.20:8899"), "acme.camera", NullLogger.Instance)
        { InnerHandler = inner };
        using var client = new HttpClient(handler);

        var send = () => client.GetAsync(url);

        if (admitted) await send.Should().NotThrowAsync();
        else await send.Should().ThrowAsync<PluginEgressNotAllowedException>();
        inner.Calls.Should().Be(admitted ? 1 : 0);
    }

    [Theory]
    [InlineData("broker.local", 8883, true)]
    [InlineData("broker.local", null, false)]
    [InlineData("broker.local", 1883, false)]
    [InlineData("other.local", 8883, false)]
    public void The_mqtt_broker_check_admits_only_the_owner_typed_host_and_port(string host, int? port, bool admitted)
    {
        var scope = new MqttBrokerScope(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([BrokerToken]),
                PluginConfigHosts.Resolve([BrokerToken], new Dictionary<string, string> { ["BrokerUrl"] = "mqtts://broker.local" }).Hosts),
            "acme.frigate");

        var admit = () => scope.Admit(new MqttConnectionOptions(Role: "frigate-events", Host: host, Port: port), NullLogger.Instance);

        if (admitted) admit.Should().NotThrow();
        else admit.Should().Throw<PluginEgressNotAllowedException>();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Under_tightening_an_owner_typed_lan_host_connects_and_a_fixed_one_does_not(bool ownerTyped, bool connects)
    {
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist()));
        var scope = ownerTyped
            ? OwnerScope("camera.local:8899")
            : PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["camera.local:8899"]));
        var policy = new PluginConnectPolicy(scope, LanOnlyThroughOwnerAddresses: true);

        guard.IsPluginConnectBlocked(policy, "camera.local", 8899, IPAddress.Parse("192.168.1.20")).Should().Be(!connects);
        guard.IsPluginConnectBlocked(policy, "camera.local", 8900, IPAddress.Parse("192.168.1.20")).Should().BeTrue(
            "a port the owner did not type is not an owner-typed address");
        guard.IsPluginConnectBlocked(policy, "camera.local", 8899, IPAddress.Loopback).Should().BeTrue(
            "loopback stays closed whatever the owner typed");
    }

    private static PluginEgressScope OwnerScope(string typed) =>
        PluginEgressScope.FromGrant(PluginHostScope.FromTokens([OnvifToken]),
            PluginConfigHosts.Resolve([OnvifToken], new Dictionary<string, string> { ["OnvifHost"] = typed }).Hosts);

    private static IEnumerable<string> Flatten(object? value) => value switch
    {
        null => [],
        string text => [text],
        System.Collections.IEnumerable items => items.Cast<object?>().SelectMany(Flatten),
        _ => [value.ToString() ?? string.Empty],
    };

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class FixedGrantStore(IReadOnlyCollection<string> hosts) : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyCollection<string>, IReadOnlyCollection<string>, IReadOnlyCollection<string>)?>(
                ([PluginPermissions.HttpOutbound], [], hosts));
    }

    private sealed class RecordingWiring : ISubFacadeWiring
    {
        public PluginEgressScope? Last { get; private set; }

        public IReadOnlyDictionary<Type, object> Wire(IReadOnlyCollection<string> effectiveCodes,
            PluginDeviceTypeScope effectiveDeviceTypes, PluginEgressScope egress, PluginHostServicesContext context)
        {
            Last = egress;
            return new Dictionary<Type, object>();
        }
    }

    private string[] requestedHosts = [];

    private (PluginHostServicesFactory Factory, RecordingWiring Wiring) Build(params string[] tokens) =>
        BuildGranting(null, tokens);

    private (PluginHostServicesFactory Factory, RecordingWiring Wiring) BuildGranting(string[]? granted, params string[] tokens)
    {
        requestedHosts = [.. tokens, "api.example.com"];
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IAuditWriter>());
        var wiring = new RecordingWiring();
        var factory = new PluginHostServicesFactory(
            grantStore: new FixedGrantStore(granted ?? requestedHosts),
            scopeFactory: services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            loggerFactory: NullLoggerFactory.Instance,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "reeve-backend-0", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        return (factory, wiring);
    }

    private PluginHostServicesContext Ctx(Dictionary<string, string> config, Guid? instanceId = null,
        IPluginIssueRegistry? issues = null, ILogger? logger = null) =>
        new(PluginHostServicesFlow.SteadyState, InstanceId: instanceId ?? Guid.NewGuid(), RepositoryId: Guid.NewGuid(),
            PluginTypeId: "acme.camera",
            Requested: new PluginManifestPermissions([PluginPermissions.HttpOutbound], [], [], requestedHosts),
            SystemUserId: Guid.NewGuid(), Logger: logger ?? NullLogger.Instance,
            IssueRegistry: issues ?? Substitute.For<IPluginIssueRegistry>(),
            Config: config);
}
