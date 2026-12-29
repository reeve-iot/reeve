using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Infrastructure.Plugins;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeStateConditionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T10:00:00Z");
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public void A_device_threshold_describes_a_state()
    {
        var condition = new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>());
        condition.DescribesState(new Dictionary<string, string>
        {
            ["deviceId"] = Guid.NewGuid().ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = "lt",
            ["toValue"] = "20",
        }).Should().BeTrue();
    }

    [Fact]
    public void A_helper_comparison_describes_a_state()
    {
        var condition = new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>());
        condition.DescribesState(new Dictionary<string, string>
        {
            ["helperId"] = Guid.NewGuid().ToString(),
            ["toValue"] = "on",
        }).Should().BeTrue();
    }

    [Theory]
    [InlineData("fromValue", "off")]
    [InlineData("canonicalCapabilityKey", "")]
    public void An_edge_only_or_unresolvable_configuration_does_not(string key, string value)
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = Guid.NewGuid().ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["toValue"] = "20",
            [key] = value,
        };

        new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>())
            .DescribesState(config).Should().BeFalse();
    }

    [Fact]
    public void An_unrecognised_operator_does_not_describe_a_state_either()
    {
        new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>()).DescribesState(
            new Dictionary<string, string>
            {
                ["deviceId"] = Guid.NewGuid().ToString(),
                ["canonicalCapabilityKey"] = "sensor.temperature",
                ["operator"] = "greater",
                ["toValue"] = "20",
            }).Should().BeFalse();
    }

    [Fact]
    public void A_configuration_with_no_subject_does_not_describe_a_state()
    {
        new StateChangeStateCondition(Substitute.For<IServiceScopeFactory>())
            .DescribesState(new Dictionary<string, string> { ["toValue"] = "20" })
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(19.9, "lt", "20", true)]
    [InlineData(21.0, "lt", "20", false)]
    [InlineData(9.9, "lte", "10", true)]
    [InlineData(21.0, "gt", "20", true)]
    public async Task Answers_a_device_threshold_off_current_canonical_state(
        double temperature, string @operator, string target, bool expected)
    {
        await using var world = World.Create();
        var deviceId = world.SeedSensor(temperature);

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = @operator,
            ["toValue"] = target,
        }, CancellationToken.None);

        satisfied.Should().Be(expected);
    }

    [Fact]
    public async Task Cannot_answer_for_a_device_that_no_longer_exists()
    {
        await using var world = World.Create();

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["deviceId"] = Guid.NewGuid().ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = "lt",
            ["toValue"] = "20",
        }, CancellationToken.None);

        satisfied.Should().BeNull();
    }

    [Fact]
    public async Task Cannot_answer_for_a_capability_the_device_has_never_reported()
    {
        await using var world = World.Create();
        var deviceId = world.SeedSensor(temperature: null);

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["deviceId"] = deviceId.ToString(),
            ["canonicalCapabilityKey"] = "sensor.temperature",
            ["operator"] = "lt",
            ["toValue"] = "20",
        }, CancellationToken.None);

        satisfied.Should().BeNull();
    }

    [Theory]
    [InlineData("on", "on", true)]
    [InlineData("off", "on", false)]
    public async Task Answers_a_helper_comparison_off_its_stored_value(string stored, string target, bool expected)
    {
        await using var world = World.Create();
        var helperId = world.SeedHelper(stored);

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = target,
        }, CancellationToken.None);

        satisfied.Should().Be(expected);
    }

    [Theory]
    [InlineData("\"R\\u0026B\"", "\"R&B\"", true)]
    [InlineData("\"za\\u017C\\u00F3\\u0142\\u0107\"", "\"zażółć\"", true)]
    [InlineData("1E+16", "10000000000000000", true)]
    [InlineData("\"1.1\"", "\"1.10\"", false)]
    public async Task Answers_a_helper_comparison_by_what_its_value_means(string stored, string target, bool expected)
    {
        await using var world = World.Create();
        var helperId = world.SeedHelper(stored);

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = target,
        }, CancellationToken.None);

        satisfied.Should().Be(expected);
    }

    [Fact]
    public async Task Cannot_answer_for_a_helper_that_no_longer_exists()
    {
        await using var world = World.Create();

        var satisfied = await world.Condition.IsSatisfiedAsync(new Dictionary<string, string>
        {
            ["helperId"] = Guid.NewGuid().ToString(),
            ["toValue"] = "on",
        }, CancellationToken.None);

        satisfied.Should().BeNull();
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly ReeveDbContext _db;

        public StateChangeStateCondition Condition { get; }

        private World(ReeveDbContext db, IServiceScopeFactory scopeFactory)
        {
            _db = db;
            Condition = new StateChangeStateCondition(scopeFactory);
        }

        public static World Create()
        {
            var db = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                    .Options);

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            provider.GetService(typeof(Reeve.Infrastructure.Helpers.ILiveHelperValues))
                .Returns(new Reeve.Tests.Shared.FakeLiveHelperValues(scopeFactory));

            provider.GetService(typeof(DeviceIngestViewCache)).Returns(Reeve.Tests.Shared.HelperContexts.IngestViews(scopeFactory, Substitute.For<Reeve.Application.Abstractions.ISystemClock>()));
            provider.GetService(typeof(Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates))
                .Returns(new Reeve.Tests.Shared.FakeLiveDeviceStates(scopeFactory));

            return new World(db, scopeFactory);
        }

        public Guid SeedSensor(double? temperature)
        {
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(PluginInstanceId, $"ext-{deviceId:N}", "Sensor", "1.0", Now);
            _db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "Hall sensor", roomId: null, source, Now));
            _db.SaveChanges();

            var sensor = new CanonicalContracts.SensorDevice(
                deviceId, $"ext-{deviceId:N}", "Hall sensor", Online: true, LastUpdateUtc: Now,
                Temperature: temperature);
            _db.DeviceCurrentStates.Add(new DeviceCurrentState(
                source.Id, JsonDocument.Parse("{}"), Now, Now,
                JsonSerializer.SerializeToDocument(sensor, sensor.GetType(), SinkOptions)));
            _db.SaveChanges();
            return deviceId;
        }

        public Guid SeedHelper(string value)
        {
            var helper = new Helper(
                Guid.NewGuid(), HelperType.Boolean, "test_helper", "Test helper", value, "{}",
                attachedToLogicalDeviceId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: Now);
            _db.Helpers.Add(helper);
            _db.SaveChanges();
            return helper.Id;
        }

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();
    }
}
