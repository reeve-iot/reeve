using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class LogicalDeviceAggregateTests
{
    private readonly DateTimeOffset _now = new(2026, 4, 26, 17, 30, 0, TimeSpan.Zero);
    private readonly Guid _logicalDeviceId = Guid.NewGuid();
    private readonly Guid _pluginInstanceId = Guid.NewGuid();
    private readonly Guid _roomId = Guid.NewGuid();

    [Fact]
    public void Basic_tile_preferences_reject_more_than_two_state_keys()
    {
        Action action = () => _ = new BasicTilePreferences("auto", ["a", "b", "c"]);
        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Basic_tile_preferences_reject_duplicate_state_keys()
    {
        Action action = () => _ = new BasicTilePreferences("auto", ["temperature", "temperature"]);
        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Basic_tile_preferences_reject_unknown_visibility()
    {
        Action action = () => _ = new BasicTilePreferences("auto", null, (BasicTileVisibility)99);
        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Basic_tile_preferences_reject_unknown_presentation()
    {
        Action action = () => _ = new BasicTilePreferences("auto", null, BasicTileVisibility.Auto, (BasicTilePresentation)99);
        action.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Basic_tile_preferences_stored_before_presents_as_existed_read_as_auto()
    {
        const string storedBefore = """{"QuickAction":"brightness","StateLine":null,"Visibility":1}""";

        var preferences = JsonSerializer.Deserialize<BasicTilePreferences>(storedBefore)!;

        preferences.PresentsAs.Should().Be(BasicTilePresentation.Auto);
        preferences.QuickAction.Should().Be("brightness");
    }

    [Theory]
    [InlineData(BasicTilePresentation.Light)]
    [InlineData(BasicTilePresentation.Outlet)]
    public void Presents_as_survives_the_stored_form_and_keeps_the_preferences_from_collapsing_to_automatic(BasicTilePresentation presentsAs)
    {
        var preferences = new BasicTilePreferences(presentsAs: presentsAs);

        var roundTripped = JsonSerializer.Deserialize<BasicTilePreferences>(JsonSerializer.Serialize(preferences))!;

        roundTripped.PresentsAs.Should().Be(presentsAs);
        roundTripped.IsAuto.Should().BeFalse();
        new BasicTilePreferences().IsAuto.Should().BeTrue();
    }

    #region 1. LogicalDevice construction & invariants

    [Fact]
    public void Constructor_rejects_empty_id()
    {
        var source = CreateSource();
        Action action = () => _ = new LogicalDevice(Guid.Empty, "Light", "Name", _roomId, source, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_rejects_invalid_name(string name)
    {
        var source = CreateSource();
        Action action = () => _ = new LogicalDevice(_logicalDeviceId, "Light", name, _roomId, source, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("friendlyName");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_rejects_invalid_type(string type)
    {
        var source = CreateSource();
        Action action = () => _ = new LogicalDevice(_logicalDeviceId, type, "Name", _roomId, source, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("deviceType");
    }

    [Fact]
    public void Constructor_rejects_null_primary_source()
    {
        Action action = () => _ = new LogicalDevice(_logicalDeviceId, "Light", "Name", _roomId, null!, _now);
        action.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_rejects_mismatched_source_type()
    {
        var source = CreateSource(deviceType: "Switch");
        Action action = () => _ = new LogicalDevice(_logicalDeviceId, "Light", "Name", _roomId, source, _now);
        action.Should().Throw<DomainException>().WithMessage("*type*");
    }

    #endregion

    #region 2. DeviceSource value/entity rules

    [Fact]
    public void Create_source_initializes_correctly()
    {
        var source = new DeviceSource(_pluginInstanceId, " ext-1 ", "Light", "v1", _now);

        source.PluginInstanceId.Should().Be(_pluginInstanceId);
        source.ExternalId.Should().Be("ext-1");
        source.DeviceType.Should().Be("Light");
        source.FirmwareVersion.Should().Be("v1");
        source.Health.Should().Be(SourceHealth.Online);
        source.LastSeenAtUtc.Should().Be(_now);
    }

    [Fact]
    public void Source_requires_plugin_instance()
    {
        Action action = () => _ = new DeviceSource(Guid.Empty, "ext-1", "Light", null, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("pluginInstanceId");
    }

    [Fact]
    public void Source_requires_external_id()
    {
        Action action = () => _ = new DeviceSource(_pluginInstanceId, "", "Light", null, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("externalId");
    }

    [Fact]
    public void Source_requires_type()
    {
        Action action = () => _ = new DeviceSource(_pluginInstanceId, "ext-1", " ", null, _now);
        action.Should().Throw<ArgumentException>().WithParameterName("deviceType");
    }

    #endregion

    #region 3. AttachSource (merge)

    [Fact]
    public void AttachSource_adds_with_incremented_priority()
    {
        var device = CreateLogicalDevice();
        var secondSource = CreateSource("ext-2");

        device.AttachSource(secondSource, _now.AddMinutes(1));

        device.Sources.Should().HaveCount(2);
        device.Sources.Should().Contain(s => s.ExternalId == "ext-2" && s.Priority == 1);
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(1));
    }

    [Fact]
    public void AttachSource_rejects_mismatched_type()
    {
        var device = CreateLogicalDevice();
        var mismatch = CreateSource("ext-2", "Switch");

        Action action = () => device.AttachSource(mismatch, _now);
        action.Should().Throw<DomainException>();
    }

    [Fact]
    public void AttachSource_allows_unclassified_unknown_source()
    {
        var device = CreateLogicalDevice();
        var unknown = CreateSource("ext-2", "Unknown");

        device.AttachSource(unknown, _now.AddMinutes(1));

        device.Sources.Should().HaveCount(2);
        device.Sources.Should().Contain(s => s.ExternalId == "ext-2");
    }

    [Fact]
    public void AttachSource_allows_typed_source_into_unclassified_logical_device()
    {
        var device = new LogicalDevice(_logicalDeviceId, "Unknown", "Name", _roomId, CreateSource("ext-1", "Unknown"), _now);
        var sensor = CreateSource("ext-2", "Sensor");

        device.AttachSource(sensor, _now.AddMinutes(1));

        device.Sources.Should().HaveCount(2);
    }

    [Fact]
    public void A_device_counts_in_the_average_temperature_until_the_household_excludes_it()
    {
        var device = CreateLogicalDevice();
        device.ExcludeFromAverageTemperature.Should().BeFalse();

        device.SetExcludeFromAverageTemperature(true, _now.AddMinutes(1));
        device.ExcludeFromAverageTemperature.Should().BeTrue();
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(1));

        device.SetExcludeFromAverageTemperature(false, _now.AddMinutes(2));
        device.ExcludeFromAverageTemperature.Should().BeFalse();
    }

    [Fact]
    public void AttachSource_rejects_duplicate_source()
    {
        var device = CreateLogicalDevice();
        var duplicate = CreateSource("ext-1");

        Action action = () => device.AttachSource(duplicate, _now);
        action.Should().Throw<DomainException>();
    }

    #endregion

    #region 4. DetachSource — non-primary

    [Fact]
    public void DetachSource_removes_non_primary_and_reorders()
    {
        var source1 = CreateSource("ext-1");
        var source2 = CreateSource("ext-2");
        var source3 = CreateSource("ext-3");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, source1, _now);
        device.AttachSource(source2, _now);
        device.AttachSource(source3, _now);

        var detached = device.DetachSource(source2.Id, _now.AddMinutes(5));

        detached.Should().BeSameAs(source2);
        device.Sources.Should().HaveCount(2);
        device.Sources.Should().NotContain(s => s.Id == source2.Id);

        source1.Priority.Should().Be(0);
        source3.Priority.Should().Be(1);
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(5));
    }

    #endregion

    #region 5. DetachSource — primary

    [Fact]
    public void DetachSource_primary_promotes_next_and_retains_aggregate_id()
    {
        var source1 = CreateSource("ext-1");
        var source2 = CreateSource("ext-2");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, source1, _now);
        device.AttachSource(source2, _now);

        var detached = device.DetachSource(source1.Id, _now.AddMinutes(5));

        detached.Should().BeSameAs(source1);
        device.Id.Should().Be(_logicalDeviceId);
        device.Sources.Should().HaveCount(1);
        source2.Priority.Should().Be(0);
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(5));
    }

    [Fact]
    public void DetachSource_rejects_detaching_only_source()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.DetachSource(device.Sources.First().Id, _now);
        action.Should().Throw<DomainException>();
    }

    [Fact]
    public void DetachSource_nonexistent_sourceId_on_single_source_device_throws_SourceNotFound()
    {
        var device = CreateLogicalDevice();
        var nonExistentId = Guid.NewGuid();

        Action action = () => device.DetachSource(nonExistentId, _now);

        action.Should().Throw<SourceNotFoundDomainException>();
    }

    [Fact]
    public void DetachSource_real_only_source_throws_OnlySourceCannotBeDetached()
    {
        var device = CreateLogicalDevice();
        var realId = device.Sources.Single().Id;

        Action action = () => device.DetachSource(realId, _now);

        action.Should().Throw<OnlySourceCannotBeDetachedDomainException>();
    }

    #endregion

    #region 6. PromotePrimary

    [Fact]
    public void PromotePrimary_updates_priorities_correctly()
    {
        var s0 = CreateSource("s0");
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, s0, _now);
        device.AttachSource(s1, _now);
        device.AttachSource(s2, _now);

        device.PromotePrimary(s2.Id, _now.AddMinutes(10));

        s2.Priority.Should().Be(0);
        s0.Priority.Should().Be(1);
        s1.Priority.Should().Be(2);
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(10));
    }

    [Fact]
    public void PromotePrimary_rejects_unknown_source()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.PromotePrimary(Guid.NewGuid(), _now);
        action.Should().Throw<DomainException>().WithMessage("*not found*");
    }

    #endregion

    #region 7. ReorderPriorities

    [Fact]
    public void ReorderPriorities_applies_full_list()
    {
        var s0 = CreateSource("s0");
        var s1 = CreateSource("s1");
        var s2 = CreateSource("s2");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, s0, _now);
        device.AttachSource(s1, _now);
        device.AttachSource(s2, _now);

        device.ReorderPriorities([s1.Id, s2.Id, s0.Id], _now.AddMinutes(1));

        s1.Priority.Should().Be(0);
        s2.Priority.Should().Be(1);
        s0.Priority.Should().Be(2);
    }

    [Fact]
    public void ReorderPriorities_rejects_partial_list()
    {
        var device = CreateLogicalDevice();
        device.AttachSource(CreateSource("s2"), _now);

        Action action = () => device.ReorderPriorities([device.Sources.First().Id], _now);
        action.Should().Throw<DomainException>();
    }

    [Fact]
    public void ReorderPriorities_rejects_unknown_id()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.ReorderPriorities([Guid.NewGuid()], _now);
        action.Should().Throw<DomainException>().WithMessage("*not found*");
    }

    #endregion

    #region 8. SetFailoverPolicy

    [Fact]
    public void SetFailoverPolicy_updates_policy()
    {
        var device = CreateLogicalDevice();
        device.SetFailoverPolicy(FailoverPolicy.Sticky, _now.AddMinutes(1));
        device.FailoverPolicy.Should().Be(FailoverPolicy.Sticky);
    }

    [Fact]
    public void SetFailoverPolicy_rejects_invalid_enum()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.SetFailoverPolicy((FailoverPolicy)999, _now);
        action.Should().Throw<ArgumentException>();
    }

    #endregion

    #region 9. RecordSourceHealth + ActiveSourceId selection

    [Fact]
    public void ActiveSource_PreferPrimary_selection_logic()
    {
        var p = CreateSource("p");
        var s = CreateSource("s");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        device.AttachSource(s, _now);

        device.ActiveSourceId.Should().Be(p.Id);

        device.RecordSourceHealth(p.Id, SourceHealth.Offline, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(s.Id);

        device.RecordSourceHealth(p.Id, SourceHealth.Online, _now.AddMinutes(2));
        device.ActiveSourceId.Should().Be(p.Id);
    }

    [Fact]
    public void A_sticky_device_keeps_the_backup_after_the_primary_returns_and_leaves_it_when_it_fails()
    {
        var (device, p, s) = StickyPair();

        device.RecordSourceHealth(p.Id, SourceHealth.Offline, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(s.Id);

        device.RecordSourceHealth(p.Id, SourceHealth.Online, _now.AddMinutes(2));
        device.ActiveSourceId.Should().Be(s.Id);
        device.LastActiveSourceId.Should().Be(s.Id);

        device.RecordSourceHealth(s.Id, SourceHealth.Offline, _now.AddMinutes(3));
        device.ActiveSourceId.Should().Be(p.Id);

        device.RecordSourceHealth(s.Id, SourceHealth.Online, _now.AddMinutes(4));
        device.ActiveSourceId.Should().Be(p.Id);
    }

    [Fact]
    public void A_sticky_device_keeps_its_source_when_the_order_changes()
    {
        var (device, p, s) = StickyPair();

        device.PromotePrimary(s.Id, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(p.Id);

        device.ReorderPriorities([p.Id, s.Id], _now.AddMinutes(2));
        device.ReorderPriorities([s.Id, p.Id], _now.AddMinutes(3));
        device.ActiveSourceId.Should().Be(p.Id);
    }

    [Fact]
    public void A_device_made_sticky_keeps_the_source_that_is_active_at_that_moment()
    {
        var p = CreateSource("p");
        var s = CreateSource("s");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        device.AttachSource(s, _now);
        device.RecordSourceHealth(p.Id, SourceHealth.Offline, _now);

        device.SetFailoverPolicy(FailoverPolicy.Sticky, _now);
        device.RecordSourceHealth(p.Id, SourceHealth.Online, _now);

        device.ActiveSourceId.Should().Be(s.Id);
        device.SetFailoverPolicy(FailoverPolicy.PreferPrimary, _now);
        device.ActiveSourceId.Should().Be(p.Id);
    }

    [Fact]
    public void A_sticky_device_moves_on_when_its_active_source_is_detached_and_stays_when_another_is()
    {
        var (device, p, s) = StickyPair();
        var third = CreateSource("third");
        device.AttachSource(third, _now);
        device.RecordSourceHealth(p.Id, SourceHealth.Offline, _now);
        device.RecordSourceHealth(p.Id, SourceHealth.Online, _now);

        device.DetachSource(third.Id, _now);
        device.ActiveSourceId.Should().Be(s.Id);

        device.DetachSource(s.Id, _now);
        device.ActiveSourceId.Should().Be(p.Id);
        device.LastActiveSourceId.Should().Be(p.Id);
    }

    [Fact]
    public void A_sticky_device_stored_without_its_active_source_keeps_the_one_its_sources_name()
    {
        var p = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "p", "Light", "v1", SourceHealth.Offline, _now, 0, []);
        var s = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "s", "Light", "v1", SourceHealth.Online, _now, 1, []);
        var device = LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Name", null, FailoverPolicy.Sticky, null, [p, s], _now, _now);

        device.RecordSourceHealth(p.Id, SourceHealth.Online, _now);

        device.ActiveSourceId.Should().Be(s.Id);
    }

    private (LogicalDevice Device, DeviceSource Primary, DeviceSource Secondary) StickyPair()
    {
        var p = CreateSource("p");
        var s = CreateSource("s");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        device.AttachSource(s, _now);
        device.SetFailoverPolicy(FailoverPolicy.Sticky, _now);
        return (device, p, s);
    }

    [Fact]
    public void Sticky_behavior_is_reproducible_from_persisted_state()
    {
        var p = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "p", "Light", "v1", SourceHealth.Online, _now, 0, []);
        var s = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "s", "Light", "v1", SourceHealth.Online, _now, 1, []);

        var device = LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Name", null, FailoverPolicy.Sticky, s.Id, [p, s], _now, _now);

        device.ActiveSourceId.Should().Be(s.Id);
    }

    [Fact]
    public void ActiveSource_returns_null_when_all_offline()
    {
        var device = CreateLogicalDevice();
        device.RecordSourceHealth(device.Sources.First().Id, SourceHealth.Offline, _now);
        device.ActiveSourceId.Should().BeNull();
    }

    [Fact]
    public void ActiveSource_Degraded_is_treated_as_Healthy()
    {
        var p = CreateSource("p");
        var s = CreateSource("s");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        device.AttachSource(s, _now);

        device.RecordSourceHealth(p.Id, SourceHealth.Degraded, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(p.Id);
    }

    #endregion

    #region 10. Capability surface

    [Fact]
    public void ActiveCapabilities_reflects_active_source()
    {
        var p = CreateSource("p");
        var s = CreateSource("s");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        device.AttachSource(s, _now);

        var capsP = new[] { new DeviceCapabilityDto("onoff", "On/Off", true) };
        var capsS = new[] { new DeviceCapabilityDto("onoff", "On/Off", true), new DeviceCapabilityDto("brightness", "Brightness", true) };

        device.RecordSourceCapabilities(p.Id, capsP, _now);
        device.RecordSourceCapabilities(s.Id, capsS, _now);

        device.ActiveSourceId.Should().Be(p.Id);
        device.ActiveCapabilities.Should().HaveCount(1);

        device.RecordSourceHealth(p.Id, SourceHealth.Offline, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(s.Id);
        device.ActiveCapabilities.Should().HaveCount(2);
    }

    [Fact]
    public void RecordCapabilities_replaces_set_completely()
    {
        var p = CreateSource();
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        var initial = new[] { new DeviceCapabilityDto("a", "A", true) };
        var updated = new[] { new DeviceCapabilityDto("b", "B", false), new DeviceCapabilityDto("c", "C", true) };

        device.RecordSourceCapabilities(p.Id, initial, _now);
        p.Capabilities.Should().BeEquivalentTo(initial);

        device.RecordSourceCapabilities(p.Id, updated, _now.AddMinutes(1));

        p.Capabilities.Should().BeEquivalentTo(updated);
        p.LastSeenAtUtc.Should().Be(_now.AddMinutes(1));
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(1));
    }

    [Fact]
    public void RecordSourceCapabilities_rejects_unknown_source()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.RecordSourceCapabilities(Guid.NewGuid(), [], _now);
        action.Should().Throw<DomainException>().WithMessage("*not found*");
    }

    [Fact]
    public void RecordSourceCapabilities_bumps_UpdatedAtUtc()
    {
        var p = CreateSource();
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Name", null, p, _now);
        var future = _now.AddMinutes(5);

        device.RecordSourceCapabilities(p.Id, [], future);

        device.UpdatedAtUtc.Should().Be(future);
    }

    #endregion

    #region 11. Hydration

    [Fact]
    public void Hydrate_restores_logical_device_with_persisted_state()
    {
        var sourceId = Guid.NewGuid();
        var caps = new[] { new DeviceCapabilityDto("onoff", "On/Off", true) };
        var source = DeviceSource.Hydrate(sourceId, _pluginInstanceId, "ext", "Light", "v1", SourceHealth.Degraded, _now, 0, caps);
        var updatedAt = _now.AddHours(1);

        var device = LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Lamp", _roomId, FailoverPolicy.Sticky, sourceId, [source], _now, updatedAt);

        device.Id.Should().Be(_logicalDeviceId);
        device.DeviceType.Should().Be("Light");
        device.FriendlyName.Should().Be("Lamp");
        device.RoomId.Should().Be(_roomId);
        device.FailoverPolicy.Should().Be(FailoverPolicy.Sticky);
        device.LastActiveSourceId.Should().Be(sourceId);
        device.CreatedAtUtc.Should().Be(_now);
        device.UpdatedAtUtc.Should().Be(updatedAt);
        device.Sources.Should().ContainSingle().Which.Should().BeSameAs(source);
    }

    [Fact]
    public void Hydrate_rejects_empty_source_list()
    {
        Action action = () => LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Name", null, FailoverPolicy.PreferPrimary, null, [], _now, _now);
        action.Should().Throw<DomainException>().WithMessage("*at least one source*");
    }

    [Fact]
    public void Hydrate_rejects_mismatched_source_type()
    {
        var mismatch = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "ext", "Switch", null, SourceHealth.Online, _now, 0, []);
        Action action = () => LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Name", null, FailoverPolicy.PreferPrimary, null, [mismatch], _now, _now);
        action.Should().Throw<DomainException>().WithMessage("*mismatched device type*");
    }

    #endregion

    #region 12. Friendly name & room

    [Fact]
    public void SetCriticalCapabilityKeys_stores_canonical_sorted_json()
    {
        var device = CreateLogicalDevice();

        device.SetCriticalCapabilityKeys(new[] { "outlet.channels[1].isOn", " light.isOn ", "light.isOn", "  ", "" });

        device.CriticalCapabilityKeysJson.Should().Be("[\"light.isOn\",\"outlet.channels[1].isOn\"]");
    }

    [Fact]
    public void SetCriticalCapabilityKeys_empty_stores_null()
    {
        var device = CreateLogicalDevice();
        device.SetCriticalCapabilityKeys(new[] { "light.isOn" });

        device.SetCriticalCapabilityKeys(Array.Empty<string>());

        device.CriticalCapabilityKeysJson.Should().BeNull();
    }

    #endregion

    #region 13. Concurrency / time-monotonicity

    [Fact]
    public void Mutation_rejects_older_timestamp()
    {
        var device = CreateLogicalDevice();
        Action action = () => device.Rename("Name", _now.AddMinutes(-1));
        action.Should().Throw<DomainException>().WithMessage("*time*");
    }

    #endregion

    #region 14. Per-source CurrentState projection

    [Fact]
    public void CurrentState_single_source_returns_that_sources_row()
    {
        var source = CreateSource("ext-1");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Lamp", _roomId, source, _now);
        var state = AttachStateToSource(source, "{\"state\":\"ON\"}");

        device.ActiveSourceId.Should().Be(source.Id);
        device.CurrentState.Should().BeSameAs(state);
    }

    [Fact]
    public void CurrentState_with_two_sources_returns_the_active_sources_row_not_the_other()
    {
        var primary = CreateSource("primary");
        var secondary = CreateSource("secondary");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Lamp", _roomId, primary, _now);
        device.AttachSource(secondary, _now);

        var primaryState = AttachStateToSource(primary, "{\"state\":\"ON\"}");
        var secondaryState = AttachStateToSource(secondary, "{\"state\":\"OFF\"}");

        device.ActiveSourceId.Should().Be(primary.Id);
        device.CurrentState.Should().BeSameAs(primaryState);
        device.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("ON");

        device.RecordSourceHealth(primary.Id, SourceHealth.Offline, _now.AddMinutes(1));
        device.ActiveSourceId.Should().Be(secondary.Id);
        device.CurrentState.Should().BeSameAs(secondaryState);
        device.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("OFF");

        device.RecordSourceHealth(primary.Id, SourceHealth.Online, _now.AddMinutes(2));
        device.CurrentState.Should().BeSameAs(primaryState);
    }

    [Fact]
    public void CurrentState_raw_payload_content_matches_what_a_single_source_state_holds()
    {
        const string rawJson = "{\"state\":\"ON\",\"brightness\":80,\"color\":{\"r\":1,\"g\":2,\"b\":3}}";
        var source = CreateSource("ext-1");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Lamp", _roomId, source, _now);
        AttachStateToSource(source, rawJson);

        var surfaced = device.CurrentState!.RawPayloadJson!.RootElement.GetRawText();
        var expected = JsonElement.Parse(rawJson).GetRawText();
        surfaced.Should().Be(expected);
    }

    [Fact]
    public void CurrentState_is_null_when_sources_are_unloaded_or_empty()
    {
        var device = CreateLogicalDevice();
        device.CurrentState.Should().BeNull();
    }

    [Fact]
    public void Update_disposes_both_prior_documents_on_rapid_successive_updates_without_throwing()
    {
        var initialRaw = JsonDocument.Parse("{\"state\":\"OFF\"}");
        var initialTyped = JsonDocument.Parse("{\"isOn\":false}");
        var state = new DeviceCurrentState(Guid.NewGuid(), initialRaw, _now, _now, initialTyped);

        Action rapidUpdates = () =>
        {
            for (var i = 0; i < 25; i++)
            {
                var raw = JsonDocument.Parse($"{{\"seq\":{i}}}");
                var typed = JsonDocument.Parse($"{{\"isOn\":{(i % 2 == 0).ToString().ToLowerInvariant()}}}");
                state.Update(raw, _now.AddSeconds(i), _now.AddSeconds(i), typed);
            }
        };

        rapidUpdates.Should().NotThrow();
        state.RawPayloadJson!.RootElement.GetProperty("seq").GetInt32().Should().Be(24);

        var accessDisposedRaw = () => initialRaw.RootElement.GetProperty("state").GetString();
        accessDisposedRaw.Should().Throw<ObjectDisposedException>();

        var accessDisposedTyped = () => initialTyped.RootElement.GetProperty("isOn").GetBoolean();
        accessDisposedTyped.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void Update_does_not_dispose_a_still_referenced_clone()
    {
        var initialRaw = JsonDocument.Parse("{\"state\":\"ON\",\"brightness\":80}");
        var state = new DeviceCurrentState(Guid.NewGuid(), initialRaw, _now, _now);

        var snapshot = initialRaw.RootElement.Clone();

        state.Update(JsonDocument.Parse("{\"state\":\"OFF\"}"), _now.AddSeconds(1), _now.AddSeconds(1));

        var readClone = () => snapshot.GetProperty("brightness").GetInt32();
        readClone.Should().NotThrow();
        snapshot.GetProperty("brightness").GetInt32().Should().Be(80);
    }

    #endregion

    #region 15. Unknown-device type assignment

    [Fact]
    public void ReclassifySingleSource_does_not_change_an_already_classified_device()
    {
        var source = CreateSource("ext-1", "Sensor");
        var device = new LogicalDevice(_logicalDeviceId, "Sensor", "Eve", null, source, _now);
        var later = _now.AddMinutes(1);

        device.ReclassifySingleSource(source.Id, "Climate", later);

        device.DeviceType.Should().Be("Sensor");
        device.Sources.Single().DeviceType.Should().Be("Sensor");
        device.UpdatedAtUtc.Should().Be(_now);
    }

    [Fact]
    public void ReclassifySingleSource_is_noop_when_type_unchanged()
    {
        var source = CreateSource("ext-1", "Climate");
        var device = new LogicalDevice(_logicalDeviceId, "Climate", "Eve", null, source, _now);

        device.ReclassifySingleSource(source.Id, "Climate", _now.AddMinutes(1));

        device.DeviceType.Should().Be("Climate");
        device.UpdatedAtUtc.Should().Be(_now);
    }

    [Fact]
    public void ReclassifySingleSource_does_not_change_a_source_of_a_merged_device()
    {
        var s1 = CreateSource("ext-1", "Light");
        var s2 = CreateSource("ext-2", "Light");
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Multi", null, s1, _now);
        device.AttachSource(s2, _now);

        device.ReclassifySingleSource(s1.Id, "Climate", _now.AddMinutes(1));
        device.DeviceType.Should().Be("Light");
        device.Sources.Select(source => source.DeviceType).Should().NotBeEmpty().And.OnlyContain(type => type == "Light");
    }

    [Fact]
    public void ReclassifySingleSource_rejects_unknown_source()
    {
        var source = CreateSource("ext-1", "Sensor");
        var device = new LogicalDevice(_logicalDeviceId, "Sensor", "Eve", null, source, _now);

        Action act = () => device.ReclassifySingleSource(Guid.NewGuid(), "Climate", _now.AddMinutes(1));

        act.Should().Throw<SourceNotFoundDomainException>();
    }

    #endregion

    #region Physical device names

    [Fact]
    public void DisplayName_prefers_override_then_reported_then_external_id()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "matter:0x1A2B", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);

        source.DisplayName.Should().Be("matter:0x1A2B");

        device.RecordSourceReportedName(source.Id, "Living room bulb", now);
        source.DisplayName.Should().Be("Living room bulb");

        device.RenameSource(source.Id, "Reading lamp", now);
        source.DisplayName.Should().Be("Reading lamp");
    }

    [Fact]
    public void RenameSource_with_blank_clears_the_override_and_falls_back_to_reported()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);
        device.RecordSourceReportedName(source.Id, "Vendor name", now);
        device.RenameSource(source.Id, "Mine", now);

        device.RenameSource(source.Id, "   ", now);

        source.FriendlyName.Should().BeNull();
        source.DisplayName.Should().Be("Vendor name");
    }

    [Fact]
    public void RenameSourceChannel_names_one_channel_of_one_source_and_blank_clears_it()
    {
        var now = DateTimeOffset.UtcNow;
        var first = new DeviceSource(Guid.NewGuid(), "ext-1", "Outlet", null, now);
        var second = new DeviceSource(Guid.NewGuid(), "ext-2", "Outlet", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Outlet", "Plug", null, first, now);
        device.AttachSource(second, now);

        device.RenameSourceChannel(first.Id, "outlet.channels[1].isOn", " Lamp ", now);
        device.RenameSourceChannel(first.Id, "outlet.channels[2].isOn", "Heater", now);

        first.ChannelLabels.Should().Equal(new Dictionary<string, string>
        {
            ["outlet.channels[1].isOn"] = "Lamp",
            ["outlet.channels[2].isOn"] = "Heater",
        });
        second.ChannelLabels.Should().BeEmpty();

        device.RenameSourceChannel(first.Id, "outlet.channels[1].isOn", "  ", now);
        device.RenameSourceChannel(first.Id, "outlet.channels[2].isOn", null, now);

        first.ChannelLabels.Should().BeEmpty();
        first.ChannelLabelsJson.Should().BeNull();
    }

    [Fact]
    public void RenameSourceChannel_for_an_unknown_source_is_refused()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Outlet", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Outlet", "Plug", null, source, now);

        var act = () => device.RenameSourceChannel(Guid.NewGuid(), "outlet.channels[1].isOn", "Lamp", now);

        act.Should().Throw<SourceNotFoundDomainException>();
    }

    [Fact]
    public void RecordSourceReportedName_does_not_touch_the_user_override()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);
        device.RenameSource(source.Id, "Mine", now);

        device.RecordSourceReportedName(source.Id, "Vendor renamed it", now.AddMinutes(1));

        source.FriendlyName.Should().Be("Mine");
        source.ReportedName.Should().Be("Vendor renamed it");
        source.DisplayName.Should().Be("Mine");
    }

    [Fact]
    public void RecordSourceReportedName_is_a_no_op_when_unchanged()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);
        device.RecordSourceReportedName(source.Id, "Vendor name", now);
        var stamp = device.UpdatedAtUtc;

        device.RecordSourceReportedName(source.Id, "Vendor name", now.AddHours(1));

        device.UpdatedAtUtc.Should().Be(stamp);
    }

    [Fact]
    public void RenameSource_on_an_unknown_source_throws()
    {
        var now = DateTimeOffset.UtcNow;
        var source = new DeviceSource(Guid.NewGuid(), "ext-1", "Light", null, now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, now);

        var act = () => device.RenameSource(Guid.NewGuid(), "x", now);

        act.Should().Throw<SourceNotFoundDomainException>();
    }

    #endregion

    #region Logical name follows the primary source until the user renames it

    [Fact]
    public void A_never_renamed_device_adopts_the_name_its_primary_source_now_reports()
    {
        var source = CreateSource();
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Reeve", null, source, _now);
        device.RecordSourceReportedName(source.Id, "Reeve", _now);

        device.RecordSourceReportedName(source.Id, "Kitchen lamp", _now.AddMinutes(1));

        device.FriendlyName.Should().Be("Kitchen lamp");
        device.IsFriendlyNameUserSet.Should().BeFalse();
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(1));
    }

    [Fact]
    public void A_user_rename_survives_every_later_reported_name()
    {
        var source = CreateSource();
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Reeve", null, source, _now);
        device.RecordSourceReportedName(source.Id, "Reeve", _now);

        device.Rename("Hall light", _now.AddMinutes(1));
        device.RecordSourceReportedName(source.Id, "Kitchen lamp", _now.AddMinutes(2));

        device.FriendlyName.Should().Be("Hall light");
        device.IsFriendlyNameUserSet.Should().BeTrue();
    }

    [Fact]
    public void Resubmitting_the_current_name_does_not_stop_the_device_following()
    {
        var source = CreateSource();
        var device = new LogicalDevice(_logicalDeviceId, "Light", "Reeve", null, source, _now);
        device.RecordSourceReportedName(source.Id, "Reeve", _now);

        device.Rename(" Reeve ", _now.AddMinutes(1));
        device.RecordSourceReportedName(source.Id, "Kitchen lamp", _now.AddMinutes(2));

        device.FriendlyName.Should().Be("Kitchen lamp");
    }

    [Fact]
    public void A_never_renamed_device_out_of_step_with_an_unchanged_reported_name_catches_up_on_its_next_discovery()
    {
        var source = DeviceSource.Hydrate(Guid.NewGuid(), _pluginInstanceId, "ext-1", "Light", null, SourceHealth.Online, _now, 0, []);
        source.RecordReportedName("Kitchen lamp");
        var device = LogicalDevice.Hydrate(_logicalDeviceId, "Light", "Reeve", null, FailoverPolicy.PreferPrimary, null, [source], _now, _now);

        device.RecordSourceReportedName(source.Id, "Kitchen lamp", _now.AddMinutes(1));

        device.FriendlyName.Should().Be("Kitchen lamp");
        device.UpdatedAtUtc.Should().Be(_now.AddMinutes(1));
    }

    [Fact]
    public void A_standby_source_reporting_a_name_does_not_rename_the_device()
    {
        var (device, _, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");

        device.RecordSourceReportedName(standby.Id, "Zigbee ceiling v2", _now.AddMinutes(1));

        device.FriendlyName.Should().Be("Hue ceiling");
    }

    [Fact]
    public void Failover_to_the_standby_source_does_not_rename_the_device()
    {
        var (device, primary, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");

        device.RecordSourceHealth(primary.Id, SourceHealth.Offline, _now.AddMinutes(1));
        device.RecordSourceReportedName(standby.Id, "Zigbee ceiling", _now.AddMinutes(2));

        device.ActiveSourceId.Should().Be(standby.Id, "the premise is that the standby source is now serving");
        device.FriendlyName.Should().Be("Hue ceiling");
    }

    [Fact]
    public void Promoting_a_source_renames_a_never_renamed_device_at_the_next_discovery_of_any_source()
    {
        var (device, primary, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");

        device.PromotePrimary(standby.Id, _now.AddMinutes(1));
        device.FriendlyName.Should().Be("Hue ceiling", "a promote is not a discovery");

        device.RecordSourceReportedName(primary.Id, "Hue ceiling", _now.AddMinutes(2));
        device.FriendlyName.Should().Be("Zigbee ceiling");
    }

    [Fact]
    public void Reordering_sources_renames_a_never_renamed_device_at_the_next_discovery()
    {
        var (device, primary, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");

        device.ReorderPriorities([standby.Id, primary.Id], _now.AddMinutes(1));
        device.FriendlyName.Should().Be("Hue ceiling", "a reorder is not a discovery");

        device.RecordSourceReportedName(standby.Id, "Zigbee ceiling", _now.AddMinutes(2));
        device.FriendlyName.Should().Be("Zigbee ceiling");
    }

    [Fact]
    public void Detaching_the_primary_renames_a_never_renamed_remainder_at_its_next_discovery()
    {
        var (device, primary, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");

        device.DetachSource(primary.Id, _now.AddMinutes(1));
        device.FriendlyName.Should().Be("Hue ceiling", "a detach is not a discovery");

        device.RecordSourceReportedName(standby.Id, "Zigbee ceiling", _now.AddMinutes(2));
        device.FriendlyName.Should().Be("Zigbee ceiling");
    }

    [Fact]
    public void Source_order_changes_leave_a_user_renamed_device_alone()
    {
        var (device, primary, standby) = CreateTwoSourceDevice("Ceiling", "Hue ceiling", "Zigbee ceiling");
        device.Rename("Living room ceiling", _now.AddMinutes(1));

        device.PromotePrimary(standby.Id, _now.AddMinutes(2));
        device.DetachSource(primary.Id, _now.AddMinutes(3));
        device.RecordSourceReportedName(standby.Id, "Zigbee ceiling v2", _now.AddMinutes(4));

        device.FriendlyName.Should().Be("Living room ceiling");
    }

    [Fact]
    public void A_device_built_around_a_named_source_takes_that_name_at_its_next_discovery_unless_the_name_is_the_users()
    {
        var reported = CreateSource("ext-a");
        var carrier = new LogicalDevice(Guid.NewGuid(), "Light", "Placeholder", null, reported, _now);
        carrier.RecordSourceReportedName(reported.Id, "Desk lamp", _now);
        carrier.AttachSource(CreateSource("ext-b"), _now);
        carrier.DetachSource(reported.Id, _now);

        var following = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp (detached)", null, reported, _now);
        following.FriendlyName.Should().Be("Lamp (detached)", "creating a device is not a discovery");
        following.RecordSourceReportedName(reported.Id, "Desk lamp", _now.AddMinutes(1));
        following.FriendlyName.Should().Be("Desk lamp");

        var pinned = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp (detached)", null, reported, _now, friendlyNameUserSet: true);
        pinned.RecordSourceReportedName(reported.Id, "Desk lamp", _now.AddMinutes(1));
        pinned.FriendlyName.Should().Be("Lamp (detached)");
    }

    private (LogicalDevice Device, DeviceSource Primary, DeviceSource Standby) CreateTwoSourceDevice(
        string initialName, string primaryName, string standbyName)
    {
        var primary = CreateSource("ext-primary");
        var standby = CreateSource("ext-standby");
        var device = new LogicalDevice(_logicalDeviceId, "Light", initialName, null, primary, _now);
        device.AttachSource(standby, _now);
        device.RecordSourceReportedName(primary.Id, primaryName, _now);
        device.RecordSourceReportedName(standby.Id, standbyName, _now);
        return (device, primary, standby);
    }

    #endregion

    private DeviceSource CreateSource(string externalId = "ext-1", string deviceType = "Light")
    {
        return new DeviceSource(_pluginInstanceId, externalId, deviceType, "1.0", _now);
    }


    [Fact]
    public void A_device_has_no_freshness_override_until_one_is_set()
        => CreateLogicalDevice().FreshnessTtlSecondsOverride.Should().BeNull();

    [Fact]
    public void Setting_a_freshness_override_stores_it_and_moves_the_updated_timestamp()
    {
        var device = CreateLogicalDevice();
        var later = _now.AddMinutes(1);

        device.SetFreshnessTtlSecondsOverride(2400, later);

        device.FreshnessTtlSecondsOverride.Should().Be(2400);
        device.UpdatedAtUtc.Should().Be(later);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-3600)]
    public void A_non_positive_freshness_override_is_cleared_rather_than_stored(int configured)
    {
        var device = CreateLogicalDevice();
        device.SetFreshnessTtlSecondsOverride(1800, _now.AddMinutes(1));

        device.SetFreshnessTtlSecondsOverride(configured, _now.AddMinutes(2));

        device.FreshnessTtlSecondsOverride.Should().BeNull();
    }

    [Fact]
    public void Clearing_a_freshness_override_returns_the_device_to_its_default()
    {
        var device = CreateLogicalDevice();
        device.SetFreshnessTtlSecondsOverride(2400, _now.AddMinutes(1));

        device.SetFreshnessTtlSecondsOverride(null, _now.AddMinutes(2));

        device.FreshnessTtlSecondsOverride.Should().BeNull();
    }

    [Fact]
    public void A_freshness_override_cannot_be_stamped_backwards_in_time()
        => FluentActions
            .Invoking(() => CreateLogicalDevice().SetFreshnessTtlSecondsOverride(1800, _now.AddMinutes(-1)))
            .Should().Throw<Exception>();

    private LogicalDevice CreateLogicalDevice()
    {
        return new LogicalDevice(_logicalDeviceId, "Light", "Lamp", _roomId, CreateSource(), _now);
    }

    private DeviceCurrentState AttachStateToSource(DeviceSource source, string rawJson)
    {
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse(rawJson), _now, _now);
        var nav = typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!;
        nav.SetValue(source, state);
        return state;
    }
}
