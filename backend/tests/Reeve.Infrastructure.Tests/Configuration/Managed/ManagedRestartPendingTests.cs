using AwesomeAssertions;
using Reeve.Application.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedRestartPendingTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Capabilities(bool scripting) =>
        "{ \"Managed\": { \"Capabilities\": { \"CSharpScripting\": " + (scripting ? "true" : "false") + " } } }";

    private static string Home(string timeZone) =>
        "{ \"Managed\": { \"Home\": { \"Name\": \"Cabin\", \"TimeZoneId\": \"" + timeZone + "\" } } }";

    private async Task BootAsync()
    {
        harness.BootCapabilitiesAndHome();
        await harness.ValidateAsync();
    }

    [Fact]
    public async Task Switching_scripting_off_after_the_start_is_reported_as_waiting_for_a_restart_while_scripting_stays_on()
    {
        harness.Write("capabilities.json", Capabilities(true));
        await BootAsync();

        harness.Write("capabilities.json", Capabilities(false));
        harness.Poll();

        harness.Capabilities.IsOn(CapabilitySwitches.CSharpScripting).Should().BeTrue();
        var pending = harness.AwaitingRestart.Should().ContainSingle().Subject;
        pending.Feature.Should().Be(FeatureKeys.Capabilities);
        pending.Reason.Should().Contain("Managed:Capabilities").And.Contain("restart");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_section_added_after_the_start_is_reported_as_waiting_for_a_restart_and_does_not_manage_the_feature()
    {
        await BootAsync();
        harness.AwaitingRestart.Should().BeEmpty();

        harness.Write("home.json", Home("Europe/Warsaw"));
        harness.Poll();

        harness.ManagedFeatures.Keys.Should().NotContain(FeatureKeys.Home);
        var pending = harness.AwaitingRestart.Should().ContainSingle().Subject;
        pending.Feature.Should().Be(FeatureKeys.Home);
        pending.Reason.Should().Contain("Managed:Home");
    }

    [Fact]
    public async Task Removing_the_capabilities_section_after_the_start_is_reported_as_waiting_for_a_restart()
    {
        harness.Write("capabilities.json", Capabilities(false));
        await BootAsync();

        harness.Delete("capabilities.json");
        harness.Poll();

        harness.Capabilities.IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
        harness.AwaitingRestart.Should().ContainSingle().Which.Feature.Should().Be(FeatureKeys.Capabilities);
    }

    [Fact]
    public async Task The_restart_applies_the_declaration_and_nothing_waits_any_more()
    {
        harness.Write("capabilities.json", Capabilities(true));
        await BootAsync();
        harness.Write("capabilities.json", Capabilities(false));
        harness.Write("home.json", Home("Europe/Warsaw"));
        harness.Poll();
        harness.AwaitingRestart.Should().HaveCount(2);

        harness.Restart(harness.BootCapabilitiesAndHome);
        await harness.ValidateAsync();

        harness.Capabilities.IsOn(CapabilitySwitches.CSharpScripting).Should().BeFalse();
        harness.ManagedFeatures.Keys.Should().Contain(FeatureKeys.Home);
        harness.AwaitingRestart.Should().BeEmpty();
    }

    [Fact]
    public async Task Declaring_the_value_read_at_the_start_again_ends_the_wait_without_a_restart()
    {
        harness.Write("capabilities.json", Capabilities(true));
        await BootAsync();
        harness.Write("capabilities.json", Capabilities(false));
        harness.Poll();

        harness.Write("capabilities.json", Capabilities(true));
        harness.Poll();

        harness.AwaitingRestart.Should().BeEmpty();
    }

    [Fact]
    public async Task A_change_of_a_section_read_live_does_not_wait_for_a_restart()
    {
        harness.Write("home.json", Home("Europe/Warsaw"));
        await BootAsync();

        harness.Write("home.json", Home("America/New_York"));
        harness.Poll();

        harness.HomeProvider.Current!.TimeZoneId.Should().Be("America/New_York");
        harness.AwaitingRestart.Should().BeEmpty();
    }
}
