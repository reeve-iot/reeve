using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class PersistedJsonFormatTests
{
    private static readonly DateTimeOffset T0 = new(2026, 6, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Backup_codes_are_stored_as_camel_case_objects_in_order()
    {
        var set = UserBackupCodeSet.Create(Guid.NewGuid(), Guid.NewGuid(),
            [new BackupCodeEntry("h1", "s1"), new BackupCodeEntry("h<2>", "s\"2")], T0);

        set.CodesJson.Should().Be("[{\"hash\":\"h1\",\"salt\":\"s1\"},{\"hash\":\"h\\u003C2\\u003E\",\"salt\":\"s\\u00222\"}]");
    }

    [Fact]
    public void Backup_codes_are_read_whatever_the_casing_of_their_names()
    {
        var set = UserBackupCodeSet.Create(Guid.NewGuid(), Guid.NewGuid(), [new BackupCodeEntry("h1", "s1")], T0);
        typeof(UserBackupCodeSet).GetProperty(nameof(UserBackupCodeSet.CodesJson))!
            .SetValue(set, """[{"Hash":"a","SALT":"b"},{"hash":"c","salt":"d"}]""");

        set.GetCodes().Should().Equal(new BackupCodeEntry("a", "b"), new BackupCodeEntry("c", "d"));
    }

    [Fact]
    public void Consuming_a_backup_code_rewrites_the_remaining_codes()
    {
        var set = UserBackupCodeSet.Create(Guid.NewGuid(), Guid.NewGuid(),
            [new BackupCodeEntry("h1", "s1"), new BackupCodeEntry("h2", "s2")], T0);

        set.Consume("h1").Should().BeTrue();

        set.CodesJson.Should().Be("""[{"hash":"h2","salt":"s2"}]""");
        set.RemainingCount.Should().Be(1);
        set.Consume("missing").Should().BeFalse();
    }

    [Fact]
    public void Web_authn_transports_are_stored_as_a_json_array_of_strings()
    {
        var credential = Credential(["usb", "nfc"]);

        credential.TransportsJson.Should().Be("""["usb","nfc"]""");
        credential.GetTransports().Should().Equal("usb", "nfc");
    }

    [Fact]
    public void Web_authn_transports_that_are_not_an_array_of_strings_read_as_none()
    {
        var credential = Credential(["usb"]);
        var transports = typeof(UserWebAuthnCredential).GetProperty(nameof(UserWebAuthnCredential.TransportsJson))!;

        transports.SetValue(credential, "not json");
        credential.GetTransports().Should().BeEmpty();

        transports.SetValue(credential, """{"a":1}""");
        credential.GetTransports().Should().BeEmpty();

        transports.SetValue(credential, "null");
        credential.GetTransports().Should().BeEmpty();
    }

    [Fact]
    public void Channel_labels_are_stored_sorted_by_key_as_one_object()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Outlet", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Outlet", "Plug", null, source, now);

        device.RenameSourceChannel(source.Id, "outlet.channels[2].isOn", "Heater <b>", now);
        device.RenameSourceChannel(source.Id, "outlet.channels[1].isOn", "Lamp", now);

        source.ChannelLabelsJson.Should().Be("{\"outlet.channels[1].isOn\":\"Lamp\",\"outlet.channels[2].isOn\":\"Heater \\u003Cb\\u003E\"}");
        source.ChannelLabels.Should().Equal(new Dictionary<string, string>
        {
            ["outlet.channels[1].isOn"] = "Lamp",
            ["outlet.channels[2].isOn"] = "Heater <b>",
        });
    }

    [Fact]
    public void A_restore_point_is_stored_with_pascal_case_names_and_read_back_whole()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.agent",
            new[] { "http.outbound" }, new[] { "Light" }, new[] { "*" }, T0, installedVersion: "1.0.0");

        grant.SetGrantsForUpdate(["cache"], ["Switch"], ["api.example.com"], "2.0.0", T0.AddHours(1));
        grant.NoteUpdateConsent("prior", "staged");

        grant.UpdateRestorePointJson.Should().Be(
            """{"ToVersion":"2.0.0","FromVersion":"1.0.0","TakenAtUtc":"2026-06-19T13:00:00+00:00","PriorCodes":["http.outbound"],"PriorDeviceTypes":["Light"],"PriorHosts":["*"],"StagedCodes":["cache"],"StagedDeviceTypes":["Switch"],"StagedHosts":["api.example.com"],"PriorConsent":"prior","StagedConsent":"staged"}""");
        grant.UpdateRestorePoint().Should().BeEquivalentTo(new PluginGrantUpdateRestorePoint(
            "2.0.0", "1.0.0", T0.AddHours(1), ["http.outbound"], ["Light"], ["*"], ["cache"], ["Switch"], ["api.example.com"])
        {
            PriorConsent = "prior",
            StagedConsent = "staged",
        });
    }

    [Fact]
    public void A_restore_point_stored_before_consent_was_noted_is_still_read()
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.agent", ["a"], [], [], T0, installedVersion: "1.0.0");
        SetRestorePointJson(grant,
            """{"ToVersion":"2.0.0","FromVersion":null,"TakenAtUtc":"2026-06-19T13:00:00+00:00","PriorCodes":["a"],"PriorDeviceTypes":[],"PriorHosts":[],"StagedCodes":["b"],"StagedDeviceTypes":[],"StagedHosts":[]}""");

        var point = grant.UpdateRestorePoint();

        point.Should().NotBeNull();
        point!.ToVersion.Should().Be("2.0.0");
        point.FromVersion.Should().BeNull();
        point.TakenAtUtc.Should().Be(T0.AddHours(1));
        point.StagedCodes.Should().Equal("b");
        point.PriorConsent.Should().BeNull();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"ToVersion":"2.0.0"}""")]
    [InlineData("""{"tOversion":"2.0.0","PriorCodes":[],"PriorDeviceTypes":[],"PriorHosts":[],"StagedCodes":[],"StagedDeviceTypes":[],"StagedHosts":[]}""")]
    public void A_restore_point_that_is_not_whole_is_ignored(string json)
    {
        var grant = new PluginGrant(Guid.NewGuid(), "acme.agent", ["a"], [], [], T0, installedVersion: "1.0.0");
        SetRestorePointJson(grant, json);

        grant.UpdateRestorePoint().Should().BeNull();
    }

    [Fact]
    public void A_token_scope_over_named_permissions_and_devices_is_stored_in_camel_case_without_nulls()
    {
        var deviceId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var scope = new PatScope(
            PatPermissionFilter.Explicit(["devices.view", "devices.control"]),
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Devices, DeviceIds = [deviceId] });

        var json = PatScopeJson.Serialize(scope);

        json.Should().Be("""{"permissions":["devices.view","devices.control"],"devices":{"mode":"devices","deviceIds":["11111111-2222-3333-4444-555555555555"]}}""");
        PatScopeJson.TryParse(json).Should().BeEquivalentTo(scope);
    }

    [Fact]
    public void A_token_scope_over_everything_is_stored_as_a_wildcard()
    {
        var json = PatScopeJson.Serialize(PatScope.FullAccess);

        json.Should().Be("""{"permissions":["*"],"devices":{"mode":"all"}}""");
        PatScopeJson.TryParse(json)!.Permissions.IsWildcard.Should().BeTrue();
    }

    [Fact]
    public void A_token_scope_over_groups_keeps_its_group_ids()
    {
        var groupId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var scope = new PatScope(PatPermissionFilter.Wildcard,
            new PatDeviceFilter { Mode = PatDeviceFilterMode.Groups, GroupIds = [groupId] });

        var json = PatScopeJson.Serialize(scope);

        json.Should().Be("""{"permissions":["*"],"devices":{"mode":"groups","groupIds":["aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"]}}""");
        PatScopeJson.TryParse(json)!.Devices.GroupIds.Should().Equal(groupId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_token_scope_reads_as_none(string? json)
    {
        PatScopeJson.TryParse(json).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"permissions":["*"]}""")]
    [InlineData("""{"devices":{"mode":"all"}}""")]
    [InlineData("""{"permissions":["*"],"devices":{"mode":"nobody"}}""")]
    [InlineData("null")]
    [InlineData("not json")]
    public void A_token_scope_that_is_not_whole_is_refused(string json)
    {
        var act = () => PatScopeJson.TryParse(json);

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    [Fact]
    public void A_token_scope_is_read_only_with_the_names_it_was_written_with()
    {
        var act = () => PatScopeJson.TryParse("""{"Permissions":["*"],"Devices":{"Mode":"all"}}""");

        act.Should().Throw<System.Text.Json.JsonException>();
    }

    private static UserWebAuthnCredential Credential(IReadOnlyList<string> transports) =>
        UserWebAuthnCredential.Create(Guid.NewGuid(), Guid.NewGuid(), [1], [2], 0, null, transports, "key", "none", true, T0);

    private static void SetRestorePointJson(PluginGrant grant, string json) =>
        typeof(PluginGrant).GetProperty(nameof(PluginGrant.UpdateRestorePointJson))!.SetValue(grant, json);
}
