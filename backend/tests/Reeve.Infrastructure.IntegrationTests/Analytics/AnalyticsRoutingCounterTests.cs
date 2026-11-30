using System.Diagnostics.Metrics;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
public sealed class AnalyticsRoutingCounterTests
{
    private static readonly DateTimeOffset BaseTime =
        new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);


    [Fact]
    public async Task GetChartDataAsync_TwentyFourHourRange_IncrementsRoutingCounterWithRawLabel()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(GetChartDataAsync_TwentyFourHourRange_IncrementsRoutingCounterWithRawLabel));

        var clock = new TestClock(BaseTime);
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);

        var meterFactory = new CapturingMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);

        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, analyticsMetrics);

        var user = CreateHouseholdMember(dbContext, "smoke_user_raw", clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xSMOK0001", "Smoke Sensor R", "Sensor",
            null, DeviceAvailability.Online, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingCounterListener(meterFactory.Meters);
        listener.Start();

        var from = BaseTime;
        var to = BaseTime.AddHours(24);
        var request = new HistoricalChartRequest(from, to,
            [new AnalyticsSeriesConfig(device.Id, "temperature")]);

        _ = await service.GetChartDataAsync(user.Id, request);

        listener.RawCount.Should().Be(1,
            "a 24-hour chart query routes to Raw and increments source=raw exactly once");
        listener.HourlyCount.Should().Be(0,
            "the hourly variant must not be incremented for a 24-hour chart query");
    }


    [Fact]
    public async Task GetStatisticsAsync_ThirtyDayRange_IncrementsRoutingCounterWithHourlyLabel()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(GetStatisticsAsync_ThirtyDayRange_IncrementsRoutingCounterWithHourlyLabel));

        var clock = new TestClock(BaseTime);
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);

        var meterFactory = new CapturingMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);

        var service = new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, analyticsMetrics);

        var user = CreateHouseholdMember(dbContext, "smoke_user_hourly", clock.UtcNow);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xSMOK0002", "Smoke Sensor H", "Sensor",
            null, DeviceAvailability.Online, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingCounterListener(meterFactory.Meters);
        listener.Start();

        var from = BaseTime;
        var to = BaseTime.AddDays(30);
        var request = new StatisticsRequest(from, to,
            [new AnalyticsSeriesConfig(device.Id, "energy")],
            ["min", "max", "avg"]);

        _ = await service.GetStatisticsAsync(user.Id, request);

        listener.HourlyCount.Should().Be(1,
            "a 30-day statistics query routes to the hourly aggregate and increments source=hourly exactly once");
        listener.RawCount.Should().Be(0,
            "the raw variant must not be incremented for a 30-day statistics query");
    }


    private static User CreateHouseholdMember(
        Reeve.Infrastructure.Persistence.ReeveDbContext dbContext,
        string userName,
        DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
    }

    private sealed class CapturingMeterFactory : IMeterFactory
    {
        public List<Meter> Meters { get; } = new();

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            Meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in Meters)
                meter.Dispose();
        }
    }

    private sealed class RoutingCounterListener : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly HashSet<Meter> _trackedMeters;

        public long RawCount { get; private set; }
        public long HourlyCount { get; private set; }

        public RoutingCounterListener(IEnumerable<Meter> meters)
        {
            _trackedMeters = new HashSet<Meter>(meters);
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (_trackedMeters.Contains(instrument.Meter)
                        && instrument.Name == AnalyticsMetrics.RoutingCounterName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };

            _listener.SetMeasurementEventCallback<long>(OnMeasurement);
        }

        public void Start() => _listener.Start();

        private void OnMeasurement(
            Instrument instrument,
            long measurement,
            ReadOnlySpan<KeyValuePair<string, object?>> tags,
            object? state)
        {
            string? source = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "source")
                {
                    source = tag.Value as string;
                    break;
                }
            }

            if (source == AnalyticsMetrics.RoutingSourceLabel.Raw)
                RawCount += measurement;
            else if (source == AnalyticsMetrics.RoutingSourceLabel.Hourly)
                HourlyCount += measurement;
        }

        public void Dispose() => _listener.Dispose();
    }
}
