using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AnalyticsServiceTests
{
    [Fact]
    public async Task GetNumericPropertiesAsync_returns_empty_when_no_devices_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_returns_empty_when_no_devices_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user1", clock.UtcNow);

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_returns_numeric_capabilities_for_accessible_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_returns_numeric_capabilities_for_accessible_device));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user2", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0001",
            "Temp Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.temperature", "Temperature", false, "°C"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.humidity", "Humidity", false, "%"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().HaveCount(2);
        result.Should().Contain(r => r.MetricName == "sensor.temperature" && r.Unit == "°C");
        result.Should().Contain(r => r.MetricName == "sensor.humidity" && r.Unit == "%");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_offers_only_what_the_catalogue_declares_a_number()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_offers_only_what_the_catalogue_declares_a_number));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user3", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0002",
            "Motion Sensor",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "light.isOn", "Is on", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "light.color", "Color", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.motionDetected", "Motion", false, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.temperature", "Temperature", false, "°C"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().ContainSingle();
        result.Should().Contain(r => r.MetricName == "sensor.temperature");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_excludes_channel_state_capabilities()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_excludes_channel_state_capabilities));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user4", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0003",
            "Multi Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "switch.channels[0].isOn", "State", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "switch.channels[1].isOn", "State", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "outlet.power.power", "Power", false, "W"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().ContainSingle();
        result.Should().Contain(r => r.MetricName == "outlet.power.power");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_carries_the_catalogue_role_and_offers_no_raw_property()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_carries_the_catalogue_role_and_offers_no_raw_property));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_role", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xAAAA0004", "Soil probe", "Sensor", null, DeviceAvailability.Online, clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.batteryLevel", "Battery level", false, "percent"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.soilMoisture", "Soil moisture", false, "percent"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "light.brightness", "Brightness", true, "percent"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "linkquality", "Link quality", false, "lqi"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Single(r => r.MetricName == "sensor.batteryLevel").Role.Should().Be(CapabilityRole.Diagnostic);
        result.Single(r => r.MetricName == "sensor.soilMoisture").Role.Should().Be(CapabilityRole.Reading);
        result.Single(r => r.MetricName == "light.brightness").Role.Should().Be(CapabilityRole.Control);
        result.Should().NotContain(r => r.MetricName == "linkquality", "a raw property has no declared kind to chart");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_excludes_capabilities_with_allowed_values()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_excludes_capabilities_with_allowed_values));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user5", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0004",
            "Smart Plug",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "light.effect", "Effect", true, null, "[\"blink\",\"breathe\"]"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "outlet.power.power", "Power", false, "W"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().ContainSingle();
        result.Should().Contain(r => r.MetricName == "outlet.power.power");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_disambiguates_duplicate_display_names()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetNumericPropertiesAsync_disambiguates_duplicate_display_names));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user6", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0005",
            "Weather Station",
            "Sensor",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.temperature", "Temperature", false, "°C"),
            new DeviceCapability(Guid.NewGuid(), device.Id, "climate.currentTemperature", "Temperature", false, "°C"));
        await dbContext.SaveChangesAsync();

        var result = await service.GetNumericPropertiesAsync(user.Id);

        result.Should().HaveCount(2);
        result.Select(r => r.DisplayName).Should().OnlyHaveUniqueItems();
        result.Should().Contain(r => r.DisplayName == "Temperature 1");
        result.Should().Contain(r => r.DisplayName == "Temperature 2");
    }

    [Fact]
    public async Task GetChartDataAsync_does_not_throw_when_device_has_channel_state_capabilities()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetChartDataAsync_does_not_throw_when_device_has_channel_state_capabilities));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_channel_state", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            Guid.NewGuid(),
            "0xAAAA0099",
            "Multi-channel Switch",
            "Switch",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        dbContext.DeviceCapabilities.AddRange(
            new DeviceCapability(Guid.NewGuid(), device.Id, "switch.channels[0].isOn", "State L1", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "switch.channels[1].isOn", "State L2", true, null),
            new DeviceCapability(Guid.NewGuid(), device.Id, "outlet.power.power", "Power", false, "W"));
        await dbContext.SaveChangesAsync();

        var from = clock.UtcNow.AddHours(-1);
        var to = clock.UtcNow;
        var request = new HistoricalChartRequest(from, to,
            [new AnalyticsSeriesConfig(device.Id, "outlet.power.power")]);

        var result = await service.GetChartDataAsync(user.Id, request);

        result.Series.Should().ContainSingle(s => s.MetricName == "outlet.power.power");
        result.Series.Single().Points.Should().BeEmpty();
    }

    [Fact]
    public async Task GetChartDataAsync_throws_when_from_is_after_to()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetChartDataAsync_throws_when_from_is_after_to));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

        var action = async () => await service.GetChartDataAsync(
            userId,
            new HistoricalChartRequest(now, now.AddHours(-1), []));

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetChartDataAsync_returns_empty_series_when_user_has_no_device_access()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetChartDataAsync_returns_empty_series_when_user_has_no_device_access));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateUserWithNoRoles(dbContext, "user7");

        var from = clock.UtcNow.AddHours(-1);
        var to = clock.UtcNow;
        var request = new HistoricalChartRequest(from, to,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "sensor.temperature")]);

        var result = await service.GetChartDataAsync(user.Id, request);

        result.Series.Should().BeEmpty();
        result.FromUtc.Should().Be(from);
        result.ToUtc.Should().Be(to);
    }

    [Fact]
    public async Task GetStatisticsAsync_throws_when_date_range_exceeds_366_days()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatisticsAsync_throws_when_date_range_exceeds_366_days));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var userId = Guid.NewGuid();
        var from = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(400);

        var action = async () => await service.GetStatisticsAsync(
            userId,
            new StatisticsRequest(from, to, [], ["min"]));

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetStatisticsAsync_returns_empty_rows_when_user_has_no_device_access()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatisticsAsync_returns_empty_rows_when_user_has_no_device_access));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateUserWithNoRoles(dbContext, "user8");

        var from = clock.UtcNow.AddHours(-1);
        var to = clock.UtcNow;
        var request = new StatisticsRequest(from, to,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "sensor.temperature")],
            ["min", "max"]);

        var result = await service.GetStatisticsAsync(user.Id, request);

        result.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task GetStatisticsAsync_defaults_to_min_max_avg_when_no_valid_metrics_provided()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatisticsAsync_defaults_to_min_max_avg_when_no_valid_metrics_provided));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateUserWithNoRoles(dbContext, "user9");

        var from = clock.UtcNow.AddHours(-1);
        var to = clock.UtcNow;
        var request = new StatisticsRequest(from, to,
            [new AnalyticsSeriesConfig(Guid.NewGuid(), "sensor.temperature")],
            ["not_a_valid_metric"]);

        var result = await service.GetStatisticsAsync(user.Id, request);

        result.Metrics.Should().BeEquivalentTo(["min", "max", "avg"]);
    }

    [Fact]
    public async Task GetStatisticsAsync_sources_unit_from_telemetry_row_not_device_capability()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatisticsAsync_sources_unit_from_telemetry_row_not_device_capability));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_unit_row", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xCANON01", "Plug", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow);
        dbContext.DeviceCapabilities.Add(
            new DeviceCapability(Guid.NewGuid(), device.Id, "outlet.power.energy", "Energy", false, "kWh"));
        var at = clock.UtcNow.AddMinutes(-10);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), device.Id, at, "outlet.power.energy", 5000.0, null, null, "watt_hour", "normal"),
            new TelemetrySample(Guid.NewGuid(), device.Id, at.AddMinutes(2), "outlet.power.energy", 5100.0, null, null, "watt_hour", "normal"));
        await dbContext.SaveChangesAsync();

        var request = new StatisticsRequest(clock.UtcNow.AddHours(-1), clock.UtcNow,
            [new AnalyticsSeriesConfig(device.Id, "outlet.power.energy")], ["max"]);

        var result = await service.GetStatisticsAsync(user.Id, request);

        var row = result.Rows.Should().ContainSingle(r => r.MetricName == "outlet.power.energy").Subject;
        row.Unit.Should().Be("watt_hour", "the unit is read from the telemetry row, decoupled from the kWh DeviceCapability");
        row.Max.Should().Be(5100.0);
    }

    [Fact]
    public async Task GetChartDataAsync_sources_unit_from_telemetry_row_not_device_capability()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetChartDataAsync_sources_unit_from_telemetry_row_not_device_capability));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_unit_chart", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xCANON02", "Probe", "Sensor", null,
            DeviceAvailability.Online, clock.UtcNow);
        dbContext.DeviceCapabilities.Add(
            new DeviceCapability(Guid.NewGuid(), device.Id, "sensor.temperature", "Temperature", false, "°F"));
        var at = clock.UtcNow.AddMinutes(-10);
        dbContext.TelemetrySamples.Add(
            new TelemetrySample(Guid.NewGuid(), device.Id, at, "sensor.temperature", 20.5, null, null, "celsius", "normal"));
        await dbContext.SaveChangesAsync();

        var request = new HistoricalChartRequest(clock.UtcNow.AddHours(-1), clock.UtcNow,
            [new AnalyticsSeriesConfig(device.Id, "sensor.temperature")]);

        var result = await service.GetChartDataAsync(user.Id, request);

        var series = result.Series.Should().ContainSingle(s => s.MetricName == "sensor.temperature").Subject;
        series.Unit.Should().Be("celsius", "the chart unit is read from the telemetry row, not the °F DeviceCapability");
        series.Points.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetStatisticsAsync_cross_source_energy_is_unit_consistent_and_sums()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetStatisticsAsync_cross_source_energy_is_unit_consistent_and_sums));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_xsource", clock.UtcNow);

        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xCANON03", "Dual-fed Plug", "Outlet", null,
            DeviceAvailability.Online, clock.UtcNow);
        var at = clock.UtcNow.AddMinutes(-10);
        dbContext.TelemetrySamples.AddRange(
            new TelemetrySample(Guid.NewGuid(), device.Id, at, "outlet.power.energy", 1000.0, null, null, "watt_hour", "normal"),
            new TelemetrySample(Guid.NewGuid(), device.Id, at.AddMinutes(1), "outlet.power.energy", 2000.0, null, null, "watt_hour", "normal"));
        await dbContext.SaveChangesAsync();

        var request = new StatisticsRequest(clock.UtcNow.AddHours(-1), clock.UtcNow,
            [new AnalyticsSeriesConfig(device.Id, "outlet.power.energy")], ["sum"]);

        var result = await service.GetStatisticsAsync(user.Id, request);

        var row = result.Rows.Should().ContainSingle(r => r.MetricName == "outlet.power.energy").Subject;
        row.Unit.Should().Be("watt_hour", "both sources stored watt_hour, so the aggregate unit is consistent");
        row.Sum.Should().Be(3000.0, "summing across same-unit rows is meaningful (1000 + 2000 watt_hour)");
    }

    [Fact]
    public async Task GetNumericPropertiesAsync_stops_listing_a_device_hidden_after_the_access_bound_even_under_continuous_use()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(GetNumericPropertiesAsync_stops_listing_a_device_hidden_after_the_access_bound_even_under_continuous_use));
        var fake = new FakeTimeProvider();
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        var service = new AnalyticsService(
            dbContext, TestAccessContexts.Create(dbContext, fake), selector, hourlyQueries, TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, "user_bound", DateTimeOffset.UtcNow);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0xBOUND0001", "Bound Meter", "Sensor", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "outlet.power.power", "Power", false, "W"));
        await dbContext.SaveChangesAsync();

        (await service.GetNumericPropertiesAsync(user.Id)).Should().Contain(r => r.LogicalDeviceId == deviceId);

        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
            user.Id, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        for (var i = 0; i < 4; i++)
        {
            fake.Advance(TimeSpan.FromSeconds(1));
            await service.GetNumericPropertiesAsync(user.Id);
        }

        fake.Advance(TimeSpan.FromSeconds(1));
        (await service.GetNumericPropertiesAsync(user.Id)).Should().NotContain(r => r.LogicalDeviceId == deviceId);
    }

    private static readonly DateTimeOffset ChartNow = new(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

    private sealed record ChartFixture(ReeveDbContext Db, AnalyticsService Service, User User, LogicalDevice Device);

    private static async Task<ChartFixture> CreateChartFixtureAsync(
        string name, DateTimeOffset? lastSeenUtc, params DeviceCapability[] capabilities)
    {
        var dbContext = TestDbContextFactory.Create(name);
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var service = new AnalyticsService(
            dbContext, TestAccessContexts.Create(dbContext), selector, new DeviceTelemetryHourlyQueries(dbContext), TestAnalyticsMetrics.Create());
        var user = CreateHouseholdMember(dbContext, name, ChartNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), $"0x{name}", "Thermostat", "Climate", null, DeviceAvailability.Online, ChartNow);
        foreach (var capability in capabilities)
            dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, capability.CapabilityKey, capability.DisplayName, capability.IsControllable, capability.Unit));
        if (lastSeenUtc is { } seen)
            LogicalDeviceTestBuilder.AddDeviceState(dbContext, device, System.Text.Json.JsonDocument.Parse("{}"), seen, seen);
        await dbContext.SaveChangesAsync();
        return new ChartFixture(dbContext, service, user, device);
    }

    private static DeviceCapability Cap(string key, bool controllable, string? unit) =>
        new(Guid.NewGuid(), Guid.NewGuid(), key, key, controllable, unit);

    private static TelemetrySample Row(Guid deviceId, DateTimeOffset at, string metric, double value, string unit) =>
        new(Guid.NewGuid(), deviceId, at, metric, value, null, null, unit, "normal");

    [Fact]
    public async Task GetChartDataAsync_gives_a_commanded_series_the_last_report_of_each_bucket_not_their_average()
    {
        var f = await CreateChartFixtureAsync("chart_step_last", ChartNow, Cap("climate.targetTemperature", true, "celsius"), Cap("climate.currentTemperature", false, "celsius"));
        using var _ = f.Db;
        var bucketStart = ChartNow.AddHours(-3);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, bucketStart.AddMinutes(1), "climate.targetTemperature", 21.5, "celsius"),
            Row(f.Device.Id, bucketStart.AddMinutes(5), "climate.targetTemperature", 22.0, "celsius"),
            Row(f.Device.Id, bucketStart.AddMinutes(9), "climate.targetTemperature", 22.5, "celsius"),
            Row(f.Device.Id, bucketStart.AddMinutes(1), "climate.currentTemperature", 20.0, "celsius"),
            Row(f.Device.Id, bucketStart.AddMinutes(9), "climate.currentTemperature", 22.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature"), new AnalyticsSeriesConfig(f.Device.Id, "climate.currentTemperature")]));

        var target = result.Series.Single(s => s.MetricName == "climate.targetTemperature");
        target.Interpolation.Should().Be(ChartInterpolation.Step);
        target.Points.Should().ContainSingle().Which.Should().Be(new ChartDataPoint(bucketStart.AddMinutes(9), 22.5),
            "the point is the last report of the bucket, stamped when it was reported");
        var room = result.Series.Single(s => s.MetricName == "climate.currentTemperature");
        room.Interpolation.Should().Be(ChartInterpolation.Linear);
        room.Points.Should().ContainSingle().Which.Value.Should().Be(21.0, "a measurement keeps its bucket average");
    }

    [Fact]
    public async Task GetChartDataAsync_carries_a_commanded_value_in_from_before_the_window()
    {
        var f = await CreateChartFixtureAsync("chart_carry_in", ChartNow.AddMinutes(-5), Cap("climate.targetTemperature", true, "celsius"));
        using var _ = f.Db;
        var from = ChartNow.AddHours(-24);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, from.AddDays(-3), "climate.targetTemperature", 18.0, "celsius"),
            Row(f.Device.Id, from.AddHours(-5), "climate.targetTemperature", 21.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature")]));

        var target = result.Series.Single();
        target.Points.Should().BeEmpty("the setpoint did not change inside the window");
        target.CarryIn.Should().Be(new ChartDataPoint(from, 21.0), "the latest value before the window, not an older one");
        target.Unit.Should().Be("celsius", "a series with no point in the window still names its unit");
    }

    [Fact]
    public async Task GetChartDataAsync_holds_a_series_only_until_its_device_last_reported()
    {
        var lastReport = ChartNow.AddHours(-10);
        var f = await CreateChartFixtureAsync("chart_held_until", lastReport, Cap("climate.targetTemperature", true, "celsius"), Cap("climate.currentTemperature", false, "celsius"));
        using var _ = f.Db;
        f.Db.TelemetrySamples.Add(Row(f.Device.Id, ChartNow.AddHours(-12), "climate.currentTemperature", 20.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.currentTemperature")]));

        result.Series.Single().HeldUntilUtc.Should().Be(lastReport, "a device silent for ten hours is not drawn as current");
    }

    [Fact]
    public async Task GetChartDataAsync_ends_a_value_the_device_no_longer_holds_at_its_last_reading()
    {
        var f = await CreateChartFixtureAsync("chart_value_gone", null,
            Cap("light.brightness", true, "percent"), Cap("light.colorTemperature", true, "kelvin"));
        using var _ = f.Db;
        var typed = System.Text.Json.JsonSerializer.SerializeToDocument<LightDevice>(
            new LightDevice(f.Device.Id, "light-1", "Lamp", true, ChartNow, IsOn: true, Brightness: 50),
            Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire);
        var sourceId = f.Device.Sources.First(s => s.Id == f.Device.ActiveSourceId).Id;
        f.Db.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceId, System.Text.Json.JsonDocument.Parse("{}"), ChartNow, ChartNow, typedStateJson: typed));
        var lastKelvin = ChartNow.AddHours(-5);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, lastKelvin, "light.colorTemperature", 2700, "kelvin"),
            Row(f.Device.Id, lastKelvin, "light.brightness", 50, "percent"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "light.colorTemperature"), new AnalyticsSeriesConfig(f.Device.Id, "light.brightness")]));

        result.Series.Single(s => s.MetricName == "light.colorTemperature").HeldUntilUtc.Should().Be(lastKelvin);
        result.Series.Single(s => s.MetricName == "light.brightness").HeldUntilUtc.Should().Be(ChartNow);
    }

    [Fact]
    public async Task GetChartDataAsync_names_the_declared_unit_of_a_series_with_no_rows()
    {
        var f = await CreateChartFixtureAsync("chart_empty_unit", ChartNow, Cap("light.effectSpeed", true, null));
        using var _ = f.Db;

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "light.effectSpeed")]));

        result.Series.Single().Unit.Should().NotBeNull("an empty series still belongs on its own unit's chart");
    }

    [Fact]
    public async Task GetChartDataAsync_holds_nothing_when_the_device_has_no_last_report()
    {
        var f = await CreateChartFixtureAsync("chart_no_last_report", null, Cap("climate.currentTemperature", false, "celsius"));
        using var _ = f.Db;
        f.Db.TelemetrySamples.Add(Row(f.Device.Id, ChartNow.AddHours(-2), "climate.currentTemperature", 20.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.currentTemperature")]));

        result.Series.Single().HeldUntilUtc.Should().BeNull();
    }

    [Fact]
    public async Task GetChartDataAsync_does_not_carry_in_a_value_for_a_device_last_heard_before_the_window()
    {
        var from = ChartNow.AddHours(-24);
        var f = await CreateChartFixtureAsync("chart_stale_carry", from.AddHours(-2), Cap("climate.targetTemperature", true, "celsius"));
        using var _ = f.Db;
        f.Db.TelemetrySamples.Add(Row(f.Device.Id, from.AddHours(-5), "climate.targetTemperature", 21.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature")]));

        result.Series.Single().CarryIn.Should().BeNull();
    }

    [Fact]
    public async Task GetChartDataAsync_never_holds_a_cumulative_counter()
    {
        var f = await CreateChartFixtureAsync("chart_counter", ChartNow, Cap("sensor.energy", false, "watt_hour"));
        using var _ = f.Db;
        f.Db.TelemetrySamples.Add(Row(f.Device.Id, ChartNow.AddHours(-2), "sensor.energy", 1000.0, "watt_hour"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(ChartNow.AddHours(-24), ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "sensor.energy")]));

        result.Series.Single().HeldUntilUtc.Should().BeNull();
    }

    [Fact]
    public async Task GetChartDataAsync_reads_a_commanded_series_from_the_raw_rows_on_a_window_beyond_the_aggregate_threshold()
    {
        var f = await CreateChartFixtureAsync("chart_step_long_window", ChartNow, Cap("climate.targetTemperature", true, "celsius"));
        using var _ = f.Db;
        var from = ChartNow.AddDays(-14);
        var firstChange = from.AddDays(4);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, from.AddDays(-2), "climate.targetTemperature", 17.0, "celsius"),
            Row(f.Device.Id, firstChange, "climate.targetTemperature", 21.0, "celsius"),
            Row(f.Device.Id, firstChange.AddMinutes(1), "climate.targetTemperature", 22.0, "celsius"),
            Row(f.Device.Id, from.AddDays(9), "climate.targetTemperature", 18.0, "celsius"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature")]));

        var target = result.Series.Single();
        target.Interpolation.Should().Be(ChartInterpolation.Step);
        target.CarryIn.Should().Be(new ChartDataPoint(from, 17.0));
        target.Points.Select(p => p.Value).Should().Equal([22.0, 18.0],
            "the aggregate has no last value, so a long window still reads each bucket's last report");
        target.Points.First().Bucket.Should().Be(firstChange.AddMinutes(1));
    }

    [Fact]
    public async Task GetChartDataAsync_keeps_two_commanded_series_of_one_request_apart()
    {
        var f = await CreateChartFixtureAsync("chart_two_steps", ChartNow, Cap("climate.targetTemperature", true, "celsius"), Cap("cover.position", true, "percent"));
        using var _ = f.Db;
        var from = ChartNow.AddHours(-24);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, from.AddHours(-4), "climate.targetTemperature", 21.0, "celsius"),
            Row(f.Device.Id, from.AddHours(-3), "cover.position", 70.0, "percent"),
            Row(f.Device.Id, from.AddHours(5), "climate.targetTemperature", 18.0, "celsius"),
            Row(f.Device.Id, from.AddHours(6), "cover.position", 0.0, "percent"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature"), new AnalyticsSeriesConfig(f.Device.Id, "cover.position")]));

        var target = result.Series.Single(s => s.MetricName == "climate.targetTemperature");
        target.CarryIn.Should().Be(new ChartDataPoint(from, 21.0));
        target.Points.Select(p => p.Value).Should().Equal([18.0]);
        var position = result.Series.Single(s => s.MetricName == "cover.position");
        position.CarryIn.Should().Be(new ChartDataPoint(from, 70.0));
        position.Points.Select(p => p.Value).Should().Equal([0.0]);
    }

    [Fact]
    public async Task GetChartDataAsync_carries_in_the_last_numeric_value_when_a_row_before_the_window_has_none()
    {
        var f = await CreateChartFixtureAsync("chart_carry_null_row", ChartNow, Cap("climate.targetTemperature", true, "celsius"));
        using var _ = f.Db;
        var from = ChartNow.AddHours(-24);
        f.Db.TelemetrySamples.AddRange(
            Row(f.Device.Id, from.AddHours(-5), "climate.targetTemperature", 21.0, "celsius"),
            new TelemetrySample(Guid.NewGuid(), f.Device.Id, from.AddHours(-1), "climate.targetTemperature", null, "auto", null, null, "normal"));
        await f.Db.SaveChangesAsync();

        var result = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, ChartNow,
            [new AnalyticsSeriesConfig(f.Device.Id, "climate.targetTemperature")]));

        result.Series.Single().CarryIn.Should().Be(new ChartDataPoint(from, 21.0), "a row with no number is not a value to carry");
    }

    private static User CreateHouseholdMember(ReeveDbContext dbContext, string userName, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
    }

    private static User CreateUserWithNoRoles(ReeveDbContext dbContext, string userName)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.SaveChanges();
        return user;
    }
}
