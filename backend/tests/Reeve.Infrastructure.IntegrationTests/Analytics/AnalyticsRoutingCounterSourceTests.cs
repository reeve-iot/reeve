using System.Diagnostics.Metrics;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
public sealed class AnalyticsRoutingCounterSourceTests
{
    private static readonly DateTimeOffset BaseTime =
        new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);



    [Fact]
    public async Task GetChartDataAsync_IncrementsCounterExactlyOnce()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(GetChartDataAsync_IncrementsCounterExactlyOnce));

        var meterFactory = new ListMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);
        var service = BuildService(dbContext, analyticsMetrics);

        var user = SeedHouseholdMember(dbContext, "once_chart");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xT590001", "Once Chart", "Sensor",
            null, DeviceAvailability.Online, BaseTime);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingTagCollector(meterFactory.Meters);
        listener.Start();

        var request = new HistoricalChartRequest(BaseTime, BaseTime.AddHours(24),
            [new AnalyticsSeriesConfig(device.Id, "temperature")]);

        _ = await service.GetChartDataAsync(user.Id, request);

        listener.TotalIncrements.Should().Be(1,
            "GetChartDataAsync must invoke RecordRoutingDecision exactly once per call (one ChooseSource → one counter add)");
    }


    [Fact]
    public async Task GetStatisticsAsync_IncrementsCounterExactlyOnce()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(GetStatisticsAsync_IncrementsCounterExactlyOnce));

        var meterFactory = new ListMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);
        var service = BuildService(dbContext, analyticsMetrics);

        var user = SeedHouseholdMember(dbContext, "once_stats");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xT590002", "Once Stats", "Sensor",
            null, DeviceAvailability.Online, BaseTime);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingTagCollector(meterFactory.Meters);
        listener.Start();

        var request = new StatisticsRequest(BaseTime, BaseTime.AddDays(30),
            [new AnalyticsSeriesConfig(device.Id, "energy")],
            ["min", "max", "avg"]);

        _ = await service.GetStatisticsAsync(user.Id, request);

        listener.TotalIncrements.Should().Be(1,
            "GetStatisticsAsync must invoke RecordRoutingDecision exactly once per call (one ChooseSource → one counter add)");
    }


    [Fact]
    public async Task RoutingCounter_OverMixedSession_OnlyEmitsRawAndHourlyLabels()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(RoutingCounter_OverMixedSession_OnlyEmitsRawAndHourlyLabels));

        var meterFactory = new ListMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);
        var service = BuildService(dbContext, analyticsMetrics);

        var user = SeedHouseholdMember(dbContext, "closed_set");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xT590003", "Closed Set", "Sensor",
            null, DeviceAvailability.Online, BaseTime);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingTagCollector(meterFactory.Meters);
        listener.Start();

        await service.GetChartDataAsync(user.Id, new HistoricalChartRequest(
            BaseTime, BaseTime.AddHours(24),
            [new AnalyticsSeriesConfig(device.Id, "temperature")]));

        await service.GetChartDataAsync(user.Id, new HistoricalChartRequest(
            BaseTime, BaseTime.AddDays(6),
            [new AnalyticsSeriesConfig(device.Id, "temperature")]));

        await service.GetChartDataAsync(user.Id, new HistoricalChartRequest(
            BaseTime, BaseTime.AddDays(30),
            [new AnalyticsSeriesConfig(device.Id, "temperature")]));

        await service.GetStatisticsAsync(user.Id, new StatisticsRequest(
            BaseTime, BaseTime.AddDays(30),
            [new AnalyticsSeriesConfig(device.Id, "energy")],
            ["avg"]));

        listener.DistinctSourceValues
            .Should()
            .BeEquivalentTo(new[]
            {
                AnalyticsMetrics.RoutingSourceLabel.Raw,
                AnalyticsMetrics.RoutingSourceLabel.Hourly
            },
            "the 'source' label must come from the closed set {raw, hourly} only");

        listener.TotalIncrements.Should().Be(4,
            "four queries executed → exactly four routing-counter increments");
        listener.MeasurementsMissingSourceTag.Should().Be(0,
            "every routing increment must carry a 'source' tag");
        listener.NonStringSourceTagValues.Should().Be(0,
            "the 'source' tag value must always be a string");
    }


    [Fact]
    public async Task GetChartDataAsync_WhenValidationThrowsBeforeChooseSource_DoesNotIncrementCounter()
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync(
            nameof(GetChartDataAsync_WhenValidationThrowsBeforeChooseSource_DoesNotIncrementCounter));

        var meterFactory = new ListMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);
        var service = BuildService(dbContext, analyticsMetrics);

        var user = SeedHouseholdMember(dbContext, "no_count_on_throw");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, Guid.NewGuid(), "0xT590004", "Throw Probe", "Sensor",
            null, DeviceAvailability.Online, BaseTime);
        await dbContext.SaveChangesAsync();

        using var listener = new RoutingTagCollector(meterFactory.Meters);
        listener.Start();

        var request = new HistoricalChartRequest(
            BaseTime, BaseTime.AddDays(400),
            [new AnalyticsSeriesConfig(device.Id, "temperature")]);

        Func<Task> act = async () => await service.GetChartDataAsync(user.Id, request);

        await act.Should().ThrowAsync<ArgumentException>(
            "a > 366-day range must trip ValidateDateRange");

        listener.TotalIncrements.Should().Be(0,
            "no routing decision was made, so the counter must not increment on the exception path");
    }


    [Fact]
    public async Task TenConcurrentChartCalls_IncrementCounterByExactlyTen()
    {
        var meterFactory = new ListMeterFactory();
        using var analyticsMetrics = new AnalyticsMetrics(meterFactory);

        const string dbName = "concurrent_chart";
        await using var seedContext = await TestDbContextFactory.CreateAsync(dbName);

        var user = SeedHouseholdMember(seedContext, "concurrent");
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            seedContext, Guid.NewGuid(), "0xT590005", "Concurrent", "Sensor",
            null, DeviceAvailability.Online, BaseTime);
        await seedContext.SaveChangesAsync();

        using var listener = new RoutingTagCollector(meterFactory.Meters);
        listener.Start();

        const int N = 10;
        var tasks = new Task[N];
        var contexts = new ReeveDbContext[N];
        try
        {
            for (var i = 0; i < N; i++)
            {
                contexts[i] = await TestDbContextFactory.CreateAsync(
                    dbName, ensureFresh: false, ensureCreated: false);
            }

            for (var i = 0; i < N; i++)
            {
                var ctx = contexts[i];
                var svc = BuildService(ctx, analyticsMetrics);
                var request = new HistoricalChartRequest(
                    BaseTime, BaseTime.AddHours(24),
                    [new AnalyticsSeriesConfig(device.Id, "temperature")]);

                tasks[i] = Task.Run(async () =>
                {
                    _ = await svc.GetChartDataAsync(user.Id, request);
                });
            }

            await Task.WhenAll(tasks);
        }
        finally
        {
            foreach (var ctx in contexts)
            {
                if (ctx is not null)
                    await ctx.DisposeAsync();
            }
        }

        listener.TotalIncrements.Should().Be(N,
            "N concurrent GetChartDataAsync calls must produce exactly N routing-counter increments");
        listener.DistinctSourceValues.Should().Equal(AnalyticsMetrics.RoutingSourceLabel.Raw);
    }


    private static AnalyticsService BuildService(
        ReeveDbContext dbContext, AnalyticsMetrics analyticsMetrics)
    {
        var selector = new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7));
        var hourlyQueries = new DeviceTelemetryHourlyQueries(dbContext);
        return new AnalyticsService(dbContext, TestAccessContexts.Create(dbContext), selector, hourlyQueries, analyticsMetrics);
    }

    private static User SeedHouseholdMember(ReeveDbContext dbContext, string userName)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, BaseTime));
        dbContext.SaveChanges();
        return user;
    }

    private sealed class ListMeterFactory : IMeterFactory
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

    private sealed class RoutingTagCollector : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly HashSet<Meter> _trackedMeters;
        private readonly object _lock = new();
        private readonly HashSet<string> _distinctSources = new(StringComparer.Ordinal);

        public long TotalIncrements { get; private set; }
        public long MeasurementsMissingSourceTag { get; private set; }
        public long NonStringSourceTagValues { get; private set; }

        public IReadOnlyCollection<string> DistinctSourceValues
        {
            get
            {
                lock (_lock)
                    return _distinctSources.ToArray();
            }
        }

        public RoutingTagCollector(IEnumerable<Meter> meters)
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
            object? rawValue = null;
            var sawSource = false;
            foreach (var tag in tags)
            {
                if (tag.Key == "source")
                {
                    rawValue = tag.Value;
                    sawSource = true;
                    break;
                }
            }

            lock (_lock)
            {
                TotalIncrements += measurement;

                if (!sawSource)
                {
                    MeasurementsMissingSourceTag += measurement;
                    return;
                }

                if (rawValue is string s)
                {
                    _distinctSources.Add(s);
                }
                else
                {
                    NonStringSourceTagValues += measurement;
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
