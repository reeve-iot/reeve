using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Onboarding;

namespace Reeve.Domain.Tests.Onboarding;

public class OnboardingContractTests
{
    private sealed class FakeOnboardingPlugin : IReevePlugin, IDeviceOnboardingProvider
    {
        public CommissionResult NextResult { get; init; } =
            new("0x1122334455667788", "0x1", CommissionStatus.Commissioned);

        public string OnboardingKind => "matter";
        public string DisplayName => "Matter";

        public Task<OnboardingContext> GetContextAsync(CancellationToken ct) =>
            Task.FromResult(new OnboardingContext());

        public Task<CommissionResult> CompleteOnboardingAsync(
            OnboardingResult result, OnboardingContext context, CancellationToken ct) =>
            Task.FromResult(NextResult);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static OnboardingResult SampleResult() =>
        new(new NetworkLocation("192.168.1.50", 5540),
            Passcode: "20202021",
            DeviceDescriptor: new DeviceDescriptor(0x1234, 0x5678, 0x0100));

    [Fact]
    public void Onboarding_capability_is_discovered_on_the_live_plugin_instance()
    {
        IReevePlugin onboarding = new FakeOnboardingPlugin();
        IReevePlugin plain = new PlainPlugin();

        onboarding.Should().BeAssignableTo<IDeviceOnboardingProvider>(
            "the onboarding capability is a marker implemented on the live IReevePlugin instance");
        plain.Should().NotBeAssignableTo<IDeviceOnboardingProvider>(
            "a plugin that does not declare onboarding must not be offerable");

        var provider = (IDeviceOnboardingProvider)onboarding;
        provider.OnboardingKind.Should().Be("matter");
        provider.DisplayName.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Onboarding_capability_is_not_declared_on_the_plugin_factory()
    {
        typeof(IPluginFactory).Should().NotBeAssignableTo<IDeviceOnboardingProvider>();
        typeof(IPluginFactory).GetProperties()
            .Should().NotContain(p => p.PropertyType == typeof(IDeviceOnboardingProvider),
                "onboarding lives on the live IReevePlugin instance, never the static factory");
    }

    [Fact]
    public void OnboardingKind_is_a_string_and_not_an_enum()
    {
        var kind = typeof(IDeviceOnboardingProvider)
            .GetProperty(nameof(IDeviceOnboardingProvider.OnboardingKind));

        kind.Should().NotBeNull();
        kind!.PropertyType.Should().Be(typeof(string));
        kind.PropertyType.IsEnum.Should().BeFalse("the kind is never a numeric-ordinal enum");
    }

    [Fact]
    public void OnboardingKind_round_trips_as_a_string_on_the_wire()
    {
        IDeviceOnboardingProvider provider = new FakeOnboardingPlugin();

        var json = JsonSerializer.Serialize(new { onboardingKind = provider.OnboardingKind });

        json.Should().Contain("\"onboardingKind\":\"matter\"");
        json.Should().NotMatchRegex("\"onboardingKind\":\\d", "the kind must never be an ordinal number");

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("onboardingKind").ValueKind.Should().Be(JsonValueKind.String);
    }

    [Fact]
    public async Task Complete_onboarding_returns_commission_result_carrying_the_node_id()
    {
        var expected = new CommissionResult("0xDEADBEEF", "0x1", CommissionStatus.Commissioned);
        IDeviceOnboardingProvider provider = new FakeOnboardingPlugin { NextResult = expected };

        var result = await provider.CompleteOnboardingAsync(
            SampleResult(), new OnboardingContext(), CancellationToken.None);

        result.NodeId.Should().Be("0xDEADBEEF");
        result.FabricId.Should().Be("0x1");
        result.Status.Should().Be(CommissionStatus.Commissioned);
    }

    [Fact]
    public void Complete_onboarding_return_type_is_commission_result_not_a_device()
    {
        var method = typeof(IDeviceOnboardingProvider)
            .GetMethod(nameof(IDeviceOnboardingProvider.CompleteOnboardingAsync));

        method.Should().NotBeNull();
        method!.ReturnType.Should().Be(typeof(Task<CommissionResult>));

        typeof(CommissionResult).GetProperty("NodeId").Should().NotBeNull(
            "the result carries the commissioned Matter nodeId");
        typeof(CommissionResult).GetProperties().Select(p => p.Name)
            .Should().NotContain(n => n.Contains("Device", StringComparison.OrdinalIgnoreCase),
                "CommissionResult is a commissioning outcome, not a device row");
    }

    [Fact]
    public void Provider_exposes_no_device_create_or_write_member()
    {
        var verbs = new[] { "Create", "Add", "Register", "Save", "Write", "Provision", "Insert", "Upsert" };
        var deviceWords = new[] { "Device" };

        var memberNames = typeof(IDeviceOnboardingProvider).GetMembers().Select(m => m.Name).ToArray();

        memberNames.Should().NotContain(
            n => deviceWords.Any(d => n.Contains(d, StringComparison.OrdinalIgnoreCase))
                 && verbs.Any(v => n.Contains(v, StringComparison.OrdinalIgnoreCase)),
            "device creation is owned by device-sync; the onboarding seam must not write devices");

        typeof(IDeviceOnboardingProvider).GetMethods()
            .Should().NotContain(m => m.ReturnType.Name.Contains("Device", StringComparison.OrdinalIgnoreCase),
                "no onboarding member returns a device-shaped type");
    }

    [Fact]
    public void Onboarding_context_constructs_empty_and_declares_no_wifi_or_passcode_member()
    {
        var context = new OnboardingContext();

        context.Thread.Should().BeNull("the Thread dataset placeholder is absent");

        var forbidden = new[]
        {
            "credential", "wifi", "ssid", "passcode", "password", "secret", "psk", "token"
        };
        var props = typeof(OnboardingContext).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToArray();
        props.Should().NotContain(p => forbidden.Any(p.Contains),
            "OnboardingContext is free of Wi-Fi/credential fields");
    }

    [Fact]
    public void Onboarding_result_does_not_leak_the_passcode_in_its_string_form()
    {
        var result = SampleResult();

        result.Passcode.Should().Be("20202021");
        result.ToString().Should().NotContain("20202021", "the passcode is SECRET and must not appear in ToString()");
    }

    [Fact]
    public void Thread_dataset_carries_border_agent_id_and_redacts_the_secret_tlv_in_its_string_form()
    {
        const string secretTlv = "0e08DEADBEEFdatasetkey";
        var dataset = new ThreadOperationalDataset(secretTlv, BorderAgentId: "aabbccdd");

        dataset.OperationalDatasetTlv.Should().Be(secretTlv);
        dataset.BorderAgentId.Should().Be("aabbccdd");

        var text = dataset.ToString();
        text.Should().Contain("***REDACTED***", "the TLV embeds the Thread network key and must be redacted");
        text.Should().NotContain(secretTlv, "the SECRET Thread dataset TLV must never appear in ToString()");
        text.Should().Contain("aabbccdd", "BorderAgentId is a public mDNS identifier and is safe to print");
    }

    [Fact]
    public void Network_location_is_structured_and_round_trips_through_ip_port_string()
    {
        var loc = new NetworkLocation("192.168.1.50", 5540);

        loc.IpAddress.Should().Be("192.168.1.50");
        loc.Port.Should().Be(5540);
        loc.ToString().Should().Be("192.168.1.50:5540");

        NetworkLocation.Parse("10.0.0.2:5541").Should().Be(new NetworkLocation("10.0.0.2", 5541));
    }
}
