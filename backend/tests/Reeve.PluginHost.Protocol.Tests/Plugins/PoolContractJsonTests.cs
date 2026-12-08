using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Scenes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PoolContractJsonTests
{
    private static readonly Guid Id = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly Guid UserId = Guid.Parse("7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions HttpApi = new(JsonSerializerDefaults.Web);

    private static DeviceSummary Summary() => new()
    {
        Id = Id,
        SourceId = "src-1",
        FriendlyName = "Lamp",
        DeviceType = "Light",
        Availability = "Online",
        RoomId = UserId,
        RoomName = "Hall",
        CategoryId = Id,
        CategoryKey = "lighting",
        CategoryName = "Lighting",
        CapturedAtUtc = At,
        LastSeenAtUtc = At,
        Freshness = "Fresh",
        IsControllable = true,
        EffectiveAccess = Access(true),
        UnmappedProperties =
        [
            Unmapped("a", "string", "text", null, null, false, null),
            Unmapped("b", "number", 4.5, null, 10, true, "W"),
            Unmapped("c", "boolean", true, null, null, false, null),
        ],
        Capabilities = [new DeviceCapability { CapabilityKey = "isOn", DisplayName = "On", FriendlyName = "Lamp", IsControllable = true, Unit = null, AllowedValues = null }],
        AvailabilityDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light, [new CapabilityAvailability("isOn", CapabilityKind.Toggle, true, "On")]),
        CanonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["isOn"] = new(CapabilityKind.Toggle, Toggle: true),
            ["tokens"] = new(CapabilityKind.TokenSet) { Tokens = ["a", "b"] },
            ["none"] = null,
        },
        PluginTypeId = "reeve.demo",
        PluginDisplayName = "Demo",
        LocationSubject = new DeviceLocationSubject(UserId, default, "Phone"),
        Silent = false,
        RetiredAtUtc = null,
        ReplacedByDeviceId = null,
        ReplacedByFriendlyName = null,
        ReplacementRemoved = false,
        ExcludeFromAverageTemperature = false,
        LastEvent = new DeviceLastEvent { OccurredAtUtc = At, ButtonIndex = 2 },
    };

    private static DeviceDetail Detail() => new()
    {
        Id = Id,
        SourceId = "src-1",
        FriendlyName = "Lamp",
        DeviceType = "Light",
        Availability = "Online",
        RoomId = null,
        RoomName = null,
        CategoryId = null,
        CategoryKey = null,
        CategoryName = null,
        CapturedAtUtc = At,
        LastSeenAtUtc = null,
        Freshness = "Fresh",
        State = JsonDocument.Parse("""{"isOn":true}""").RootElement.Clone(),
        IsControllable = true,
        Capabilities = [new DeviceCapability { CapabilityKey = "isOn", DisplayName = "On", FriendlyName = null, IsControllable = true, Unit = null, AllowedValues = ["a"] }],
        EffectiveAccess = Access(false),
        UnmappedProperties = [Unmapped("n", "number", 3, null, null, false, null)],
        RecentCommands = [new DeviceCommandLogEntry { Id = Id, CommandName = "set", Status = "Completed", PayloadJson = "{}", FailureReason = null, CreatedAtUtc = At, CompletedAtUtc = At }],
        AvailabilityDescriptor = null,
        CanonicalState = null,
        PluginTypeId = null,
        PluginDisplayName = null,
        LocationSubject = null,
        FreshnessTtlSecondsOverride = 30,
        FreshnessTtlSecondsEffective = null,
        RetiredAtUtc = null,
        ReplacedByDeviceId = UserId,
        ReplacedByFriendlyName = null,
        ReplacementRemoved = false,
        ExcludeFromAverageTemperature = false,
    };

    private static EffectiveDeviceAccess Access(bool canControl) => new()
    {
        DeviceId = Id,
        CanView = true,
        CanControl = canControl,
        ResolutionSource = "role",
        OverrideMode = canControl ? null : "view",
        IsTimeRestricted = !canControl,
        IsWithinAllowedWindow = canControl,
    };

    private static DeviceUnmappedProperty Unmapped(string key, string valueType, object? value, double? min, double? max, bool readOnly, string? unit) => new()
    {
        Key = key,
        DisplayName = key.ToUpperInvariant(),
        ValueType = valueType,
        CurrentValue = value,
        AllowedValues = null,
        MinValue = min,
        MaxValue = max,
        IsReadOnly = readOnly,
        Unit = unit,
        Description = null,
    };

    private static SceneSummary Scene() => new()
    {
        Id = Id,
        Name = "Evening",
        Description = "Dim",
        IsEnabled = true,
        ActionCount = 3,
        LastActivatedAtUtc = At,
        CreatedAtUtc = At,
        UpdatedAtUtc = At,
        ModelFindingCount = 1,
        ModelWarningCount = 0,
        MissingDeviceActionCount = 2,
    };

    [Fact]
    public void A_device_summary_survives_the_wire()
    {
        AssertSurvives(Summary());
    }

    [Fact]
    public void A_device_detail_survives_the_wire()
    {
        AssertSurvives(Detail());
    }

    [Fact]
    public void A_device_command_result_survives_the_wire()
    {
        AssertSurvives(new DeviceCommandResult
        {
            CommandLogId = Id,
            DeviceId = UserId,
            CommandName = "set",
            Status = "Failed",
            FailureReason = "offline",
            CreatedAtUtc = At,
            CompletedAtUtc = null,
        });
    }

    [Fact]
    public void A_canonical_command_request_with_every_value_shape_survives_the_wire_with_the_json_the_http_api_gives()
    {
        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            [
                DeviceCommandValue.Toggle("isOn", true),
                DeviceCommandValue.Enum("mode", "heat"),
                DeviceCommandValue.Number("brightness", 42.5),
                DeviceCommandValue.Text("label", "hello"),
                DeviceCommandValue.OpenEnum("effect", "rainbow"),
                DeviceCommandValue.TokenSet("areas", ["kitchen", "hall"]),
                DeviceCommandValue.Color("color", new ColorValue(10, 20, 30)),
            ]);

        AssertSurvives(request);
    }

    [Fact]
    public void A_scene_summary_survives_the_wire()
    {
        AssertSurvives(Scene());
    }

    [Fact]
    public void Json_that_does_not_bind_is_refused_with_value_not_carried_and_the_type_name()
    {
        var notAScene = JsonDocument.Parse("""{"id":"not-a-guid"}""").RootElement;

        var bind = () => PoolContractJson.FromElement<SceneSummary>(notAScene);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummary)));
    }

    [Fact]
    public void Json_null_is_refused_with_value_not_carried_and_the_type_name()
    {
        var bind = () => PoolContractJson.FromElement<SceneSummary>(JsonDocument.Parse("null").RootElement);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummary)));
    }

    [Fact]
    public void An_undefined_element_is_refused_with_value_not_carried_and_the_type_name()
    {
        var bind = () => PoolContractJson.FromElement<SceneSummary>(default);

        bind.Should().Throw<PoolCallException>()
            .Where(error => error.Code == PluginCallCodes.ValueNotCarried && error.Message.Contains(nameof(SceneSummary)));
    }

    [Fact]
    public void A_type_the_contract_does_not_carry_is_refused_with_its_name()
    {
        var write = () => PoolContractJson.ToElement(new Version(1, 2));
        var read = () => PoolContractJson.FromElement<SceneDetail>(JsonDocument.Parse("{}").RootElement);

        write.Should().Throw<InvalidOperationException>().Where(error => error.Message.Contains(nameof(Version)));
        read.Should().Throw<InvalidOperationException>().Where(error => error.Message.Contains(nameof(SceneDetail)));
    }

    [Fact]
    public void The_collections_the_facades_carry_survive_the_wire()
    {
        var detail = Detail();
        var scene = Scene();

        AssertSurvives<IReadOnlyCollection<DeviceSummary>>([Summary(), Summary()]);
        AssertSurvives<IReadOnlyCollection<DeviceDetail>>([detail]);
        AssertSurvives<IReadOnlyCollection<SceneSummary>>([scene]);
        AssertSurvives<IReadOnlyCollection<SceneSummary>>([]);
    }

    [Fact]
    public void Every_required_member_of_a_carried_record_is_on_the_wire_even_when_it_is_null()
    {
        RequiredOnTheWire(Summary()).Should().BeEmpty();
        RequiredOnTheWire(Detail()).Should().BeEmpty();
        RequiredOnTheWire(Scene()).Should().BeEmpty();
        RequiredOnTheWire(new DeviceCommandResult
        {
            CommandLogId = Id, DeviceId = UserId, CommandName = "set", Status = "Failed", FailureReason = null, CreatedAtUtc = At, CompletedAtUtc = null,
        }).Should().BeEmpty();
    }

    [Fact]
    public void A_wire_answer_missing_a_required_member_is_refused_while_the_complete_one_binds()
    {
        var complete = PoolContractJson.ToElement(Scene());
        var members = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(complete.GetRawText())!;
        members.Remove("modelFindingCount");
        var incomplete = JsonSerializer.SerializeToElement(members);

        var bind = () => PoolContractJson.FromElement<SceneSummary>(incomplete);

        PoolContractJson.FromElement<SceneSummary>(complete).Id.Should().Be(Id);
        bind.Should().Throw<PoolCallException>().Where(error => error.Code == PluginCallCodes.ValueNotCarried);
    }

    private static IReadOnlyList<string> RequiredOnTheWire<T>(T value) =>
        RequiredOnTheWire(typeof(T), PoolContractJson.ToElement(value), typeof(T).Name).ToList();

    private static IEnumerable<string> RequiredOnTheWire(Type type, JsonElement wire, string path)
    {
        foreach (var property in type.GetProperties())
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var isRequired = property.GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), true).Length > 0;
            if (!wire.TryGetProperty(name, out var member))
            {
                if (isRequired)
                    yield return $"{path}.{name}";
                continue;
            }

            var memberType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (member.ValueKind == JsonValueKind.Object && IsRecordWithMembers(memberType))
            {
                foreach (var missing in RequiredOnTheWire(memberType, member, $"{path}.{name}"))
                    yield return missing;
            }
            else if (member.ValueKind == JsonValueKind.Array && ElementTypeOf(memberType) is { } elementType && IsRecordWithMembers(elementType))
            {
                var index = 0;
                foreach (var item in member.EnumerateArray())
                {
                    foreach (var missing in RequiredOnTheWire(elementType, item, $"{path}.{name}[{index}]"))
                        yield return missing;
                    index++;
                }
            }
        }
    }

    private static bool IsRecordWithMembers(Type type) =>
        type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("System", StringComparison.Ordinal) != true;

    private static Type? ElementTypeOf(Type type) =>
        type.IsArray ? type.GetElementType()
        : type.IsGenericType && type.GetGenericArguments().Length == 1 ? type.GetGenericArguments()[0]
        : null;

    private static void AssertSurvives<T>(T value)
    {
        var expected = JsonSerializer.Serialize(value, HttpApi);

        var element = PoolContractJson.ToElement(value);
        var read = PoolContractJson.FromElement<T>(element);

        element.GetRawText().Should().Be(expected);
        PoolContractJson.ToElement(read).GetRawText().Should().Be(expected);
    }
}
