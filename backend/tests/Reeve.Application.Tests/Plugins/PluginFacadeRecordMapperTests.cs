using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;
using Xunit;

namespace Reeve.Application.Tests.Plugins;

public sealed class PluginFacadeRecordMapperTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly Type[] SharedWithoutValue =
    [
        typeof(BasicTilePreferencesDto),
        typeof(CapabilityAvailabilityDescriptor),
        typeof(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>),
        typeof(DeviceLocationSubject),
    ];

    private sealed record Outbound(Type Dto, Func<object, object> Map, string[] DtoOnly);

    private static readonly Dictionary<string, Outbound> OutboundFamilies = new()
    {
        ["device summary"] = new(typeof(TypedDeviceSummaryResponse), dto => PluginFacadeRecordMapper.ToRecord((TypedDeviceSummaryResponse)dto), ["basicTilePreferences"]),
        ["device detail"] = new(typeof(TypedDeviceDetailResponse), dto => PluginFacadeRecordMapper.ToRecord((TypedDeviceDetailResponse)dto), ["basicTilePreferences"]),
        ["device command result"] = new(typeof(DeviceCommandResponse), dto => PluginFacadeRecordMapper.ToRecord((DeviceCommandResponse)dto), []),
        ["device history"] = new(typeof(DeviceHistoryResponse), dto => PluginFacadeRecordMapper.ToRecord((DeviceHistoryResponse)dto), []),
        ["scene summary"] = new(typeof(SceneSummaryResponse), dto => PluginFacadeRecordMapper.ToRecord((SceneSummaryResponse)dto), ["icon", "color"]),
        ["scene detail"] = new(typeof(SceneResponse), dto => PluginFacadeRecordMapper.ToRecord((SceneResponse)dto), ["icon", "color"]),
        ["scene activation"] = new(typeof(SceneActivationResult), dto => PluginFacadeRecordMapper.ToRecord((SceneActivationResult)dto), []),
        ["room"] = new(typeof(RoomResponse), dto => PluginFacadeRecordMapper.ToRecord((RoomResponse)dto), ["sortOrder", "icon"]),
        ["home"] = new(typeof(HomeResponse), dto => PluginFacadeRecordMapper.ToRecord((HomeResponse)dto), []),
        ["workflow create result"] = new(typeof(CreateWorkflowResponse), dto => PluginFacadeRecordMapper.ToRecord((CreateWorkflowResponse)dto), []),
        ["workflow update result"] = new(typeof(UpdateWorkflowResponse), dto => PluginFacadeRecordMapper.ToRecord((UpdateWorkflowResponse)dto), []),
        ["workflow import requirements"] = new(typeof(WorkflowImportValidationResult), dto => PluginFacadeRecordMapper.ToRecord((WorkflowImportValidationResult)dto), []),
        ["trigger type"] = new(typeof(TriggerTypeResponse), dto => PluginFacadeRecordMapper.ToRecord((TriggerTypeResponse)dto), []),
        ["expression schema node"] = new(typeof(ExpressionContextSchemaNode), dto => PluginFacadeRecordMapper.ToRecord((ExpressionContextSchemaNode)dto), []),
    };

    public static TheoryData<string> OutboundNames() => [.. OutboundFamilies.Keys];

    [Theory]
    [MemberData(nameof(OutboundNames))]
    public void A_host_answer_reaches_the_plugin_with_every_member_carried_over(string family)
    {
        var (dtoType, map, dtoOnly) = OutboundFamilies[family];
        var dto = new DistinctValueFactory(SharedWithoutValue).Create(dtoType);

        var record = map(dto!);

        AssertSame(Shape(record), Shape(dto!, dtoOnly), family);
    }

    [Fact]
    public void A_list_of_host_answers_keeps_its_members_and_their_order()
    {
        var factory = new DistinctValueFactory(SharedWithoutValue);
        var scenes = new[] { factory.Create<SceneSummaryResponse>(), factory.Create<SceneSummaryResponse>() };

        var records = scenes.ToRecords();

        records.Select(scene => scene.Id).Should().Equal(scenes.Select(scene => scene.Id));
        records.Select(scene => scene.Name).Should().Equal(scenes.Select(scene => scene.Name));
    }

    [Fact]
    public void A_history_filter_reaches_the_host_with_every_member_carried_over()
    {
        var filter = new DistinctValueFactory().Create<DeviceHistoryFilter>();

        var query = PluginFacadeRecordMapper.ToDto(filter);

        AssertSame(Shape(query), Shape(filter), nameof(query));
        query.MetricName.Should().NotBeNullOrEmpty();
        query.Limit.Should().Be(filter.Limit);
    }

    [Fact]
    public void A_new_workflow_reaches_the_host_with_every_member_carried_over()
    {
        var workflow = new DistinctValueFactory().Create<NewWorkflow>();

        var request = PluginFacadeRecordMapper.ToDto(workflow);

        AssertSame(Shape(request), Shape(workflow), nameof(request));
    }

    [Fact]
    public void A_workflow_update_reaches_the_host_with_every_member_carried_over()
    {
        var update = new DistinctValueFactory().Create<WorkflowUpdate>();

        var request = PluginFacadeRecordMapper.ToDto(update);

        AssertSame(Shape(request), Shape(update), nameof(request));
    }

    [Fact]
    public void A_workflow_import_reaches_the_host_with_every_member_carried_over()
    {
        var import = new DistinctValueFactory().Create<WorkflowImport>();

        var request = PluginFacadeRecordMapper.ToDto(import);

        AssertSame(Shape(request), Shape(import), nameof(request));
    }

    private static void AssertSame(JsonNode actual, JsonNode expected, string because) =>
        JsonNode.DeepEquals(actual, expected).Should().BeTrue(
            "{0}: the mapped value must carry every member the source carried\nmapped: {1}\nsource: {2}",
            because, actual.ToJsonString(), expected.ToJsonString());

    private static JsonNode Shape(object value, params string[] omittedNames)
    {
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), Wire)!;
        Omit(node, omittedNames);
        return node;
    }

    private static void Omit(JsonNode? node, string[] names)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var name in names)
                    members.Remove(name);
                foreach (var member in members)
                    Omit(member.Value, names);
                break;
            case JsonArray items:
                foreach (var item in items)
                    Omit(item, names);
                break;
        }
    }
}
