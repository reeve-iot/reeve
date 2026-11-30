using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public class CameraPlateRecognizedTriggerPluginTests
{
    private readonly CapturingLogger<CameraPlateRecognizedTriggerPlugin> _logger = new();
    private readonly ILogger<InfrastructureDeviceEventFeed> _feedLogger =
        Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly List<IReadOnlyDictionary<string, object?>?> _fires = [];
    private readonly List<string?> _keys = [];

    public CameraPlateRecognizedTriggerPluginTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_feedLogger);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    private TriggerContext Context => new(Guid.NewGuid(), (fireKey, payload, ct) =>
    {
        _keys.Add(fireKey);
        _fires.Add(payload);
        return Task.CompletedTask;
    });

    private Dictionary<string, string> Config(string? plates = null, string? matchMode = null)
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        if (plates is not null) config["plates"] = plates;
        if (matchMode is not null) config["matchMode"] = matchMode;
        return config;
    }

    private CameraPlateRecognizedTriggerPlugin MakePlugin(Dictionary<string, string> config)
        => new(_feed, config, _logger);

    private DeviceEventSnapshot Recognition(
        Guid? deviceId = null,
        string eventType = DeviceEventTypeTokens.CameraPlateRecognized,
        string? plate = "WX 12345",
        double? plateScore = 0.88,
        string? zone = "gate",
        string? eventId = "1755000123.9-77ab01")
        => new(
            deviceId ?? _deviceId,
            eventType,
            new DeviceEventPayload(Zone: zone)
            {
                EventId = eventId,
                Plate = plate,
                PlateScore = plateScore,
            },
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_recognition_without_an_observed_at_fires_a_payload_named_key_and_one_with_it_does_not()
    {
        await MakePlugin(Config(matchMode: "any")).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);
        await _feed.PublishAsync(Recognition() with { ObservedAtUtc = DateTimeOffset.UtcNow }, CancellationToken.None);

        _keys.Should().HaveCount(2);
        FireDedupKey.IsPayloadNamed(_keys[0]).Should().BeTrue("without an observed-at the key names only the payload");
        FireDedupKey.IsPayloadNamed(_keys[1]).Should().BeFalse("the device-reported observed-at names the occurrence");
    }

    [Fact]
    public async Task Ignores_a_recognition_from_another_camera()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(deviceId: Guid.NewGuid()), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Ignores_an_object_detection_from_the_same_camera()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(
            Recognition(eventType: DeviceEventTypeTokens.CameraObjectDetected), CancellationToken.None);

        _fires.Should().BeEmpty(
            because: "the recognition is its own event token precisely so the two do not have to be told "
                + "apart by looking at the payload");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_recognition_carrying_no_plate_is_nothing_to_match(string? plate)
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: plate), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_fire_after_being_stopped()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task In_list_fires_for_a_watched_plate_however_either_side_wrote_it()
    {
        var plugin = MakePlugin(Config(plates: "wx-12345\nGD98765", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX 12345"), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("  WX12345  ")]
    [InlineData("\tWX12345\n")]
    [InlineData("wx 12-345")]
    public async Task A_padded_plate_from_the_camera_still_matches_the_list(string reported)
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: reported), CancellationToken.None);

        _fires.Should().HaveCount(1,
            because: "both sides are normalised — a filter stricter than the list it was typed into would "
                + "read as a trigger that simply never fires");
    }

    [Fact]
    public async Task In_list_does_not_fire_for_a_plate_nobody_watches()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Theory]
    [InlineData("WX1234")]
    [InlineData("WX123456")]
    [InlineData("XWX12345")]
    public async Task A_plate_that_merely_resembles_a_watched_one_does_not_match(string reported)
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: reported), CancellationToken.None);

        _fires.Should().BeEmpty(
            because: "the list is matched whole, not by prefix or substring — a gate that opens for a "
                + "near-miss is worse than one that does not open at all");
    }

    [Fact]
    public async Task Not_in_list_fires_for_the_stranger_and_stays_quiet_for_the_household()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "notInList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX12345"), CancellationToken.None);
        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().HaveCount(1);
        _fires.Single()!["plate"].Should().Be("ZZ99999");
    }

    [Fact]
    public async Task Any_fires_for_both_and_matched_is_what_tells_them_apart()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX12345"), CancellationToken.None);
        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().HaveCount(2);
        _fires[0]!["matched"].Should().Be(true);
        _fires[1]!["matched"].Should().Be(false);
    }

    [Fact]
    public async Task Matched_is_list_membership_in_every_mode()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "notInList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Single()!["matched"].Should().Be(false,
            because: "matched says whether the plate was ON THE LIST, not whether the trigger fired — the "
                + "trigger firing is already implied by there being an envelope at all");
    }

    [Fact]
    public async Task In_list_with_an_empty_list_never_fires()
    {
        var plugin = MakePlugin(Config(plates: "  \n\n", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);

        _fires.Should().BeEmpty(because: "nothing is on an empty list");
    }

    [Fact]
    public async Task Not_in_list_with_an_empty_list_fires_on_every_plate()
    {
        var plugin = MakePlugin(Config(plates: null, matchMode: "notInList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX12345"), CancellationToken.None);
        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().HaveCount(2,
            because: "every plate is 'not on' an empty list; the field description says so rather than "
                + "leaving the operator to find out");
    }

    [Fact]
    public async Task An_unset_match_mode_behaves_as_in_list()
    {
        var plugin = MakePlugin(Config(plates: "WX12345"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX12345"), CancellationToken.None);
        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Fact]
    public async Task An_unset_match_mode_is_the_expected_case_and_is_not_warned_about()
    {
        var plugin = MakePlugin(Config(plates: "WX12345"));
        await plugin.StartAsync(Context, CancellationToken.None);

        _logger.Warnings.Should().BeEmpty(
            because: "an operator who never touched the field made no mistake, and a warning on the default "
                + "would fire for every trigger ever saved");
    }

    [Fact]
    public async Task A_match_mode_that_is_none_of_the_three_narrows_the_trigger_and_says_so()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "not in list"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "ZZ99999"), CancellationToken.None);

        _fires.Should().BeEmpty("an unreadable mode narrows to inList rather than widening to any");
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain("not in list").And.Contain("inList",
            because: "narrowing is the safe direction but it is silent, and the operator's automation now "
                + "never fires for a reason nothing else would ever tell them");
    }

    [Fact]
    public async Task The_warning_about_an_unreadable_mode_does_not_carry_a_plate()
    {
        var plugin = MakePlugin(Config(plates: "WX12345\nGD98765", matchMode: "in-list"));
        await plugin.StartAsync(Context, CancellationToken.None);

        _logger.Warnings.Should().ContainSingle()
            .Which.Should().NotContain("WX12345").And.NotContain("GD98765",
                because: "a registration number is personal data and the backend log is not where it belongs");
    }

    [Fact]
    public async Task The_envelope_carries_the_recognition()
    {
        var plugin = MakePlugin(Config(plates: "WX12345", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);

        var envelope = _fires.Single();
        envelope.Should().NotBeNull();
        envelope!["deviceId"].Should().Be(_deviceId.ToString());
        envelope["eventType"].Should().Be(DeviceEventTypeTokens.CameraPlateRecognized);
        envelope["eventId"].Should().Be("1755000123.9-77ab01");
        envelope["plate"].Should().Be("WX 12345");
        envelope["plateScore"].Should().Be(0.88);
        envelope["zone"].Should().Be("gate");
        envelope["matched"].Should().Be(true);
        envelope.Keys.Should().HaveCount(7);
    }

    [Fact]
    public async Task The_envelope_carries_the_plate_as_the_camera_read_it()
    {
        var plugin = MakePlugin(Config(plates: "wx-12345", matchMode: "inList"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(plate: "WX 12345"), CancellationToken.None);

        _fires.Single()!["plate"].Should().Be("WX 12345",
            because: "normalisation is how we COMPARE, not what we report — a notification saying 'WX 12345' "
                + "is what a person recognises");
    }

    [Fact]
    public async Task The_envelope_never_carries_the_reserved_keys()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);

        _fires.Single().Should().NotContainKey("id").And.NotContainKey("firedAt");
    }

    [Fact]
    public async Task A_recognition_the_camera_reported_thinly_still_fires_with_present_empty_keys()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(
            Recognition(plateScore: null, zone: null, eventId: null), CancellationToken.None);

        var envelope = _fires.Single();
        envelope!.Keys.Should().HaveCount(7,
            because: "absent detail is a present key holding null, so ${trigger.zone} renders empty rather "
                + "than failing the node");
        envelope["zone"].Should().BeNull();
        envelope["plateScore"].Should().BeNull();
        envelope["eventId"].Should().BeNull();
    }

    private static CameraPlateRecognizedTriggerPluginFactory Factory()
        => new(Substitute.For<IDeviceEventFeed>());

    [Fact]
    public void The_trigger_type_id_and_display_name_are_the_ones_the_design_names()
    {
        Factory().TriggerTypeId.Should().Be("CameraPlateRecognized");
        Factory().DisplayName.Should().Be("Camera — plate recognised");
    }

    [Fact]
    public void The_configuration_schema_is_exactly_the_three_fields_of_the_design()
    {
        Factory().ConfigurationSchema.Select(f => f.Name).Should().BeEquivalentTo(
            ["deviceId", "plates", "matchMode"]);
        Factory().ConfigurationSchema.Where(f => f.Required).Select(f => f.Name)
            .Should().BeEquivalentTo(["deviceId"]);
    }

    [Fact]
    public void The_plate_list_tells_the_operator_it_holds_plates_and_not_people()
        => Factory().ConfigurationSchema.Single(f => f.Name == "plates").Description
            .Should().Contain("no names",
                because: "associating a plate with a person is explicitly out of scope, and the field is "
                    + "where somebody would otherwise try it");

    [Fact]
    public void The_description_warns_that_a_plate_can_be_forged()
        => Factory().Description.Should().Contain("forged",
            because: "the per-instance broker is anonymous on the pod network, and the cost of a wrong "
                + "firing here is an open gate");

    [Fact]
    public void The_match_mode_field_says_what_an_empty_list_does_in_each_direction()
    {
        var matchMode = Factory().ConfigurationSchema.Single(f => f.Name == "matchMode");

        matchMode.Description.Should().Contain("never fires").And.Contain("every plate");
    }

    [Fact]
    public void The_fire_payload_schema_is_the_envelope_the_design_names()
        => Factory().FirePayloadSchema.Select(f => f.Name).Should().BeEquivalentTo(
            ["deviceId", "eventType", "eventId", "plate", "plateScore", "zone", "matched"]);

    [Fact]
    public void The_zone_payload_field_says_it_is_the_first_zone_the_camera_reported()
        => Factory().FirePayloadSchema.Single(f => f.Name == "zone").Description
            .Should().Contain("first zone");

    [Fact]
    public async Task What_the_factory_declares_is_exactly_what_a_fire_carries()
    {
        var plugin = MakePlugin(Config(matchMode: "any"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Recognition(), CancellationToken.None);

        _fires.Single()!.Keys.Should().BeEquivalentTo(
            Factory().FirePayloadSchema.Select(f => f.Name),
            because: "a declared leaf the fire never carries resolves to null in every expression that uses it");
    }

    [Fact]
    public void Both_camera_trigger_types_are_registered_with_the_built_ins()
    {
        var plugins = new BuiltInAutomationPlugins(
            Substitute.For<IDeviceStateFeed>(),
            Substitute.For<IDeviceEventFeed>(),
            new Lazy<IUserLocationFeed>(Substitute.For<IUserLocationFeed>()),
            Substitute.For<IWebhookTriggerService>(),
            Substitute.For<IServiceScopeFactory>(),
            new Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider(),
            Substitute.For<ILoggerFactory>(),
            Substitute.For<ISystemClock>(),
            Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            new Lazy<ICooldownGate>(Substitute.For<ICooldownGate>()));

        plugins.GetTriggerPluginFactories().Select(f => f.TriggerTypeId)
            .Should().Contain(["CameraObjectDetected", "CameraPlateRecognized"]);
    }
}
