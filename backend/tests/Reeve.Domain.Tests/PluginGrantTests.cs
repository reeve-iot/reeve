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

    private static PluginGrant Installed() => new(Guid.NewGuid(), "acme.agent",
        new[] { "http.outbound", "devices.read" }, new[] { "Light" }, new[] { "*" }, T0, installedVersion: "1.0.0");

    [Fact]
    public void Restoring_a_staged_update_puts_back_the_grant_in_force_before_it()
    {
        var grant = Installed();
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, new[] { "Light", "Switch" }, new[] { "config:Field:host" }, "2.0.0", T0.AddHours(1));

        grant.RestoreBeforeUpdate(T0.AddHours(2)).Should().BeTrue();

        grant.GrantedCodes().Should().BeEquivalentTo(new[] { "http.outbound", "devices.read" });
        grant.GrantedDeviceTypes().Should().Equal("Light");
        grant.GrantedHosts().Should().Equal("*");
        grant.UpdateRestorePoint().Should().BeNull();
    }

    [Fact]
    public void Staging_the_same_version_again_keeps_the_grant_from_before_the_first_staging()
    {
        var grant = Installed();
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "cloud.example.com" }, "2.0.0", T0.AddHours(2));

        grant.UpdateRestorePoint()!.TakenAtUtc.Should().Be(T0.AddHours(2), "a restage is judged by its own rollout, not an earlier one");
        grant.RestoreBeforeUpdate(T0.AddHours(3)).Should().BeTrue();

        grant.GrantedHosts().Should().Equal("*");
    }

    [Fact]
    public void An_owner_edit_or_a_commit_of_the_staged_version_drops_the_restore_point()
    {
        var edited = Installed();
        edited.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        edited.SetGrants(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "cloud.example.com" }, T0.AddHours(2));

        var committed = Installed();
        committed.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        committed.SetInstalledVersion("2.0.0", T0.AddHours(2));

        edited.RestoreBeforeUpdate(T0.AddHours(3)).Should().BeFalse();
        edited.GrantedHosts().Should().Equal("cloud.example.com");
        committed.RestoreBeforeUpdate(T0.AddHours(3)).Should().BeFalse();
        committed.GrantedHosts().Should().Equal("api.example.com");
    }

    [Fact]
    public void Undoing_a_staged_write_restores_the_grant_and_the_restore_point_it_replaced()
    {
        var grant = Installed();
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        var running = grant.UpdateRestorePointJson;

        var before = grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "cloud.example.com" }, "3.0.0", T0.AddHours(2));
        grant.UndoStagedUpdate(before);

        grant.GrantedHosts().Should().Equal("api.example.com");
        grant.UpdateRestorePointJson.Should().Be(running);
        grant.UpdatedAtUtc.Should().Be(T0.AddHours(1));
    }

    [Fact]
    public void A_restore_point_taken_under_another_installed_release_is_dropped_and_never_restored()
    {
        var grant = Installed();
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "config:Field:host" }, "2.0.0", T0.AddHours(1));
        var point = grant.UpdateRestorePointJson;
        grant.SetInstalledVersion("3.0.0", T0.AddHours(2));
        typeof(PluginGrant).GetProperty(nameof(PluginGrant.UpdateRestorePointJson))!.SetValue(grant, point);

        grant.RestoreBeforeUpdate(T0.AddHours(3)).Should().BeFalse();

        grant.GrantedHosts().Should().Equal("config:Field:host");
        grant.UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public void Staging_another_version_before_the_first_settles_keeps_the_grant_of_the_installed_release()
    {
        var grant = Installed();
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "cloud.example.com" }, "3.0.0", T0.AddHours(2));

        grant.UpdateRestorePoint()!.ToVersion.Should().Be("3.0.0");
        grant.UpdateRestorePoint()!.TakenAtUtc.Should().Be(T0.AddHours(2));
        grant.RestoreBeforeUpdate(T0.AddHours(3)).Should().BeTrue();
        grant.GrantedHosts().Should().Equal("*");
    }

    [Fact]
    public void The_grant_of_the_installed_release_is_the_prior_grant_while_an_update_is_staged()
    {
        var grant = Installed();
        grant.GrantOfInstalledRelease().Hosts.Should().Equal("*");

        grant.SetGrantsForUpdate(new[] { "http.outbound" }, Array.Empty<string>(), new[] { "api.example.com" }, "2.0.0", T0.AddHours(1));
        grant.GrantOfInstalledRelease().Hosts.Should().Equal("*");
        grant.GrantOfInstalledRelease().DeviceTypes.Should().Equal("Light");

        grant.SetInstalledVersion("2.0.0", T0.AddHours(2));
        grant.GrantOfInstalledRelease().Hosts.Should().Equal("api.example.com");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"ToVersion\":\"2.0.0\"}")]
    public void A_malformed_restore_point_reads_as_none_and_restores_nothing(string json)
    {
        var grant = Installed();
        typeof(PluginGrant).GetProperty(nameof(PluginGrant.UpdateRestorePointJson))!.SetValue(grant, json);

        grant.UpdateRestorePoint().Should().BeNull();
        grant.RestoreBeforeUpdate(T0.AddHours(1)).Should().BeFalse();
        grant.GrantedHosts().Should().Equal("*");
    }
}
