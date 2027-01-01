using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PluginGrantTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Ctor_round_trips_codes_and_device_types_through_csv()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            grantedCodes: new[] { "devices.read", "cache" },
            grantedDeviceTypes: new[] { "Climate", "Lock" },
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: T0);

        grant.GrantedCodes().Should().BeEquivalentTo(new[] { "devices.read", "cache" });
        grant.GrantedDeviceTypes().Should().BeEquivalentTo(new[] { "Climate", "Lock" });
        grant.CreatedAtUtc.Should().Be(T0);
        grant.UpdatedAtUtc.Should().Be(T0);
        grant.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public void Ctor_dedupes_and_drops_blanks_in_csv()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            grantedCodes: new[] { "cache", "cache", "", "  ", "devices.read" },
            grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: Array.Empty<string>(),
            createdAtUtc: T0);

        grant.GrantedCodes().Should().BeEquivalentTo(new[] { "cache", "devices.read" });
        grant.GrantedDeviceTypes().Should().BeEmpty();
    }

    [Fact]
    public void Empty_repository_id_is_rejected()
    {
        var act = () => new PluginGrant(Guid.Empty, "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0);
        act.Should().Throw<ArgumentException>().WithParameterName("repositoryId");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Blank_plugin_type_id_is_rejected(string? pluginTypeId)
    {
        var act = () => new PluginGrant(Guid.NewGuid(), pluginTypeId!,
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0);
        act.Should().Throw<ArgumentException>().WithParameterName(nameof(pluginTypeId));
    }

    [Fact]
    public void Installed_version_defaults_to_null_and_round_trips_through_ctor()
    {
        var bundled = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0);
        bundled.InstalledVersion.Should().BeNull();

        var fromRepo = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0,
            installedVersion: "1.2.3");
        fromRepo.InstalledVersion.Should().Be("1.2.3");
    }

    [Fact]
    public void SetInstalledVersion_updates_version_and_bumps_updated_at()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0);

        var t1 = T0.AddMinutes(5);
        grant.SetInstalledVersion("2.0.0", t1);

        grant.InstalledVersion.Should().Be("2.0.0");
        grant.UpdatedAtUtc.Should().Be(t1);
        grant.CreatedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void SetGrants_replaces_the_set_and_bumps_updated_at()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            new[] { "devices.read" }, new[] { "Climate" }, Array.Empty<string>(), T0);

        var t1 = T0.AddMinutes(5);
        grant.SetGrants(new[] { "devices.read", "devices.control" }, new[] { "Climate", "Fan" }, Array.Empty<string>(), t1);

        grant.GrantedCodes().Should().BeEquivalentTo(new[] { "devices.read", "devices.control" });
        grant.GrantedDeviceTypes().Should().BeEquivalentTo(new[] { "Climate", "Fan" });
        grant.UpdatedAtUtc.Should().Be(t1);
        grant.CreatedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void BundledRepositoryId_is_not_empty_and_is_accepted_by_ctor()
    {
        PluginGrant.BundledRepositoryId.Should().NotBe(Guid.Empty);

        var act = () => new PluginGrant(PluginGrant.BundledRepositoryId, "acme.bundled",
            new[] { "devices.read" }, Array.Empty<string>(), Array.Empty<string>(), T0);
        act.Should().NotThrow();
    }

    [Fact]
    public void Ctor_round_trips_hosts_through_csv()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            grantedCodes: new[] { "http.outbound" }, grantedDeviceTypes: Array.Empty<string>(),
            grantedHosts: new[] { "api.spotify.com", "*.spotify.com" }, createdAtUtc: T0);
        grant.GrantedHosts().Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com" });
        grant.GrantedHostsCsv.Should().Be("api.spotify.com,*.spotify.com");
    }

    [Fact]
    public void Ctor_with_no_hosts_yields_empty_csv_deny_all_sentinel()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), T0);
        grant.GrantedHostsCsv.Should().BeEmpty("empty hosts CSV is deny-all egress");
        grant.GrantedHosts().Should().BeEmpty();
    }

    [Fact]
    public void Ctor_dedupes_and_drops_blanks_in_hosts_csv()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            Array.Empty<string>(), Array.Empty<string>(),
            new[] { "api.spotify.com", "api.spotify.com", "", "  ", "*.spotify.com" }, T0);
        grant.GrantedHosts().Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com" });
    }

    [Fact]
    public void SetGrants_replaces_hosts_and_bumps_updated_at()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.thermostat",
            new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.spotify.com" }, T0);
        var t1 = T0.AddMinutes(5);
        grant.SetGrants(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "*" }, t1);
        grant.GrantedHosts().Should().BeEquivalentTo(new[] { "*" });
        grant.UpdatedAtUtc.Should().Be(t1);
        grant.CreatedAtUtc.Should().Be(T0);
    }

    [Fact]
    public void A_view_with_another_consent_changes_only_the_repository_and_the_consent_profile()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.agent",
            ["http.outbound"], ["Light"], ["api.example.com"], T0, installedVersion: "1.0.0");
        var repositoryId = Guid.NewGuid();

        var view = grant.WithConsentOf(repositoryId, profile: null);

        view.Should().NotBeSameAs(grant);
        view.RepositoryId.Should().Be(repositoryId);
        view.GrantedCodes().Should().Equal("http.outbound");
        view.GrantedDeviceTypes().Should().Equal("Light");
        view.GrantedHosts().Should().Equal("api.example.com");
        view.InstalledVersion.Should().Be("1.0.0");
        grant.RepositoryId.Should().NotBe(repositoryId);
    }
}
