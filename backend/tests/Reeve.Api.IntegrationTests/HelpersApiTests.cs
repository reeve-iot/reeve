using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReeveWorkflow.Core.Compilation;
using DraftAnalysisRequest = ReeveWorkflow.Editor.DraftAnalysisRequest;
using DraftAnalysisResponse = ReeveWorkflow.Editor.DraftAnalysisResponse;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class HelpersApiTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public HelpersApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = _defaultUserId;
    }

    [Fact]
    public async Task An_expression_cannot_read_a_device_hidden_from_its_author()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test");
        var hiddenId = await _factory.CreateLogicalDeviceAsync("Light", "Hidden", null, pluginId, "ext-hidden");
        await _factory.CreateLogicalDeviceAsync("Light", "Visible", null, pluginId, "ext-visible");
        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(
                new DeviceAccessOverride(TestAuthHandler.UserId, hiddenId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var preview = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest("${device.Hidden.light.isOn}"));
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean().Should().BeFalse(
            "holding helpers.manage widens which helpers a user manages, not which devices they may read");
        var absent = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest("${device.Absent.light.isOn}"));
        absent.StatusCode.Should().Be(preview.StatusCode);
        (await absent.Content.ReadAsStringAsync()).Should().Be(
            (await preview.Content.ReadAsStringAsync()).Replace("Hidden", "Absent", StringComparison.Ordinal),
            "a hidden device must not be told apart from one that does not exist");

        var create = await _client.PostAsJsonAsync("api/helpers", new CreateHelperRequest(
            "ExpressionDerived", "peek", "Peek", "null", "{}", null,
            ExpressionBody: "${device.Hidden.light.isOn}", ResultType: "Boolean?"));
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a saved helper would publish the hidden device's state to every helpers reader");

        var visible = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest("${device.Visible.light.isOn}"));
        visible.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Helper_Boolean_full_CRUD_round_trip()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "vacation_mode", "Vacation Mode", "false", "{}", null);
        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();
        dto!.Type.Should().Be("Boolean");
        dto.Name.Should().Be("vacation_mode");
        dto.ValueJson.Should().Be("false");

        var getResponse = await _client.GetAsync($"api/helpers/{dto.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var getDto = await getResponse.Content.ReadFromJsonAsync<HelperDto>();
        getDto!.Id.Should().Be(dto.Id);

        var setValueResponse = await _client.PostAsJsonAsync(
            $"api/helpers/{dto.Id}/value",
            new SetHelperValueRequest("true"));
        setValueResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedDto = await setValueResponse.Content.ReadFromJsonAsync<HelperDto>();
        updatedDto!.ValueJson.Should().Be("true");
        updatedDto.Version.Should().BeGreaterThan(getDto.Version);
        (await _client.GetFromJsonAsync<HelperDto>($"api/helpers/{dto.Id}"))!.Version.Should().Be(updatedDto.Version);
        (await _client.GetFromJsonAsync<HelperDto[]>("api/helpers"))!.Single(h => h.Id == dto.Id)
            .Version.Should().Be(updatedDto.Version);

        var updateResponse = await _client.PutAsJsonAsync(
            $"api/helpers/{dto.Id}",
            new UpdateHelperRequest("Vacation Mode Updated", "{}"));
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updateDto = await updateResponse.Content.ReadFromJsonAsync<HelperDto>();
        updateDto!.DisplayName.Should().Be("Vacation Mode Updated");

        var listResponse = await _client.GetAsync("api/helpers");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await listResponse.Content.ReadFromJsonAsync<HelperDto[]>();
        list.Should().ContainSingle(h => h.Id == dto.Id).Which.ValueJson.Should().Be("true");
        updateDto.Version.Should().Be(updatedDto.Version);

        var deleteResponse = await _client.DeleteAsync($"api/helpers/{dto.Id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getAfterDelete = await _client.GetAsync($"api/helpers/{dto.Id}");
        getAfterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Helper_Number_full_CRUD_round_trip()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "Number",
            "thermostat_target",
            "Thermostat Target",
            "21.5",
            """{"min":10.0,"max":30.0}""",
            null);

        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();
        dto!.Type.Should().Be("Number");
        dto.ValueJson.Should().StartWith("21.5");

        var setValueResponse = await _client.PostAsJsonAsync(
            $"api/helpers/{dto.Id}/value",
            new SetHelperValueRequest("25.0"));
        setValueResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var setOutOfRangeResponse = await _client.PostAsJsonAsync(
            $"api/helpers/{dto.Id}/value",
            new SetHelperValueRequest("99.0"));
        setOutOfRangeResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errDto = await setOutOfRangeResponse.Content.ReadFromJsonAsync<HelperErrorResponse>();
        errDto!.ErrorCode.Should().Be("value_out_of_range");
    }

    [Fact]
    public async Task Helper_Counter_full_CRUD_round_trip()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "Counter",
            "button_presses",
            "Button Presses",
            "0",
            """{"min":0,"max":100}""",
            null);

        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();
        dto!.Type.Should().Be("Counter");

        var incrementResponse = await _client.PostAsJsonAsync(
            $"api/helpers/{dto.Id}/increment",
            new IncrementHelperRequest(5L));
        incrementResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var incremented = await incrementResponse.Content.ReadFromJsonAsync<HelperDto>();
        incremented!.ValueJson.Should().Be("5");

        var getResponse = await _client.GetAsync($"api/helpers/{dto.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Schedule")]
    [InlineData("Timer")]
    [InlineData("")]
    public async Task Create_with_a_type_that_names_nothing_returns_400(string unknownType)
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(unknownType, "my_helper", "My Helper", "{}", "{}", null);
        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Create_same_name_same_scope_returns_409()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "my_flag", "My Flag", "false", "{}", null);
        var firstResponse = await _client.PostAsJsonAsync("api/helpers", create);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var secondResponse = await _client.PostAsJsonAsync("api/helpers", create);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var error = await secondResponse.Content.ReadFromJsonAsync<HelperErrorResponse>();
        error!.ErrorCode.Should().Be("helper_name_conflict");
    }

    [Fact]
    public async Task Create_same_name_different_scope_succeeds()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var deviceId = await _factory.CreateLogicalDeviceAsync("Light", "Kitchen Light", null, pluginId, "ext-1");

        var globalCreate = new CreateHelperRequest("Boolean", "vacation_mode", "Vacation Mode", "false", "{}", null);
        var globalResponse = await _client.PostAsJsonAsync("api/helpers", globalCreate);
        globalResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var attachedCreate = new CreateHelperRequest("Boolean", "vacation_mode", "Vacation Mode", "false", "{}", deviceId);
        var attachedResponse = await _client.PostAsJsonAsync("api/helpers", attachedCreate);
        attachedResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var attachedDto = await attachedResponse.Content.ReadFromJsonAsync<HelperDto>();
        attachedDto!.AttachedToLogicalDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task Delete_logical_device_cascades_to_attached_helper()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var deviceId = await _factory.CreateLogicalDeviceAsync("Light", "Kitchen Light", null, pluginId, "ext-1");

        var create = new CreateHelperRequest("Boolean", "motion_sensor", "Motion Sensor", "false", "{}", deviceId);
        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var helperDto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();

        var getResponse = await _client.GetAsync($"api/helpers/{helperDto!.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = await dbContext.LogicalDevices.FindAsync(deviceId);
            if (device != null)
            {
                dbContext.LogicalDevices.Remove(device);
                await dbContext.SaveChangesAsync();
            }
        }

        var getAfterCascade = await _client.GetAsync($"api/helpers/{helperDto.Id}");
        getAfterCascade.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "cascade delete on LogicalDevice should remove attached helpers");
    }

    [Fact]
    public async Task Create_exceeding_hard_cap_returns_400_helper_limit_reached()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var userId = TestAuthHandler.UserId;
            var now = DateTimeOffset.UtcNow;

            for (int i = 0; i < 500; i++)
            {
                var helper = new Helper(
                    Guid.NewGuid(),
                    HelperType.Boolean,
                    $"seeded_helper_{i:D4}",
                    $"Seeded Helper {i}",
                    "false",
                    "{}",
                    null,
                    userId,
                    now);
                dbContext.Helpers.Add(helper);
            }
            await dbContext.SaveChangesAsync();
        }

        var create = new CreateHelperRequest("Boolean", "one_too_many", "One Too Many", "false", "{}", null);
        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.Content.ReadFromJsonAsync<HelperErrorResponse>();
        error!.ErrorCode.Should().Be("helper_limit_reached");
    }

    [Fact]
    public async Task Expression_helper_name_resolves_to_current_value()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "vacation_mode", "Vacation Mode", "true", "{}", null);
        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var previewRequest = new { Expression = "expr:${helper.vacation_mode}", ContextScope = "global" };
        var previewResponse = await _client.PostAsJsonAsync("api/expressions/preview", previewRequest);
        previewResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("ok").GetBoolean().Should().BeTrue();
        result.GetProperty("type").GetString().Should().Be("Boolean");
        result.GetProperty("value").GetBoolean().Should().BeTrue(
            "vacation_mode was set to 'true' so ${helper.vacation_mode} should resolve to true");
    }

    [Fact]
    public async Task A_helper_expression_reads_an_attached_helper_by_the_names_typed()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var deviceId = await _factory.CreateLogicalDeviceAsync("Light", "KitchenLight", null, pluginId, "ext-1");
        var createResponse = await _client.PostAsJsonAsync(
            "api/helpers", new CreateHelperRequest("Number", "brightness", "Brightness", "75", "{}", deviceId));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var previewResponse = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest("${helper.KitchenLight.brightness}"));

        var result = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("ok").GetBoolean().Should().BeTrue();
        result.GetProperty("value").GetDouble().Should().Be(75);
    }

    [Fact]
    public async Task A_workflow_reads_an_attached_helper_by_its_id_and_its_check_refuses_the_names()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var deviceId = await _factory.CreateLogicalDeviceAsync("Light", "KitchenLight", null, pluginId, "ext-1");
        var createResponse = await _client.PostAsJsonAsync(
            "api/helpers", new CreateHelperRequest("Number", "brightness", "Brightness", "75", "{}", deviceId));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var helper = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
        var helperId = helper.GetProperty("id").GetGuid();
        var workflow = await _client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            "Brightness", null, ReadingWorkflow($"{helperId:N}"), null,
            JsonSerializer.Serialize(new[] { new { name = "brightness", type = "Number" } })));
        workflow.EnsureSuccessStatusCode();
        var workflowId = (await workflow.Content.ReadCreatedWorkflowAsync())!.Id;
        (await _client.PostAsJsonAsync($"api/helpers/{helperId}/value", new { ValueJson = "80" })).EnsureSuccessStatusCode();

        var run = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        var check = await _client.PostAsJsonAsync(
            "api/workflows/analysis", new DraftAnalysisRequest(null, 1, ReadingWorkflow("KitchenLight.brightness")));

        run.EnsureSuccessStatusCode();
        (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("brightness").GetDouble().Should().Be(80);
        check.EnsureSuccessStatusCode();
        var analysis = await check.Content.ReadFromJsonAsync<DraftAnalysisResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        });
        analysis!.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.RuleId == CompilationRules.ExpressionUnknownNamespace)
            .Which.Message.Should().Contain("helper.KitchenLight.brightness");
    }

    private static string ReadingWorkflow(string helper) => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
            new { id = "read1", blockTypeId = "Expression", configuration = new { Expression = "expr:${helper." + helper + "}" } },
            new { id = "out1", blockTypeId = "WorkflowOutput", configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "in1", targetNodeId = "read1", mappings = new { } },
            new
            {
                id = "c2", sourceNodeId = "read1", targetNodeId = "out1",
                mappings = new { brightness = new { type = "direct", sourceOutputName = "Result" } },
            },
        },
    }));

    [Fact]
    public async Task Create_ExpressionDerived_with_oversized_body_is_rejected_by_transport_validation()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var hugeBody = "1" + string.Concat(Enumerable.Repeat("+1", 10_000));
        var create = new CreateHelperRequest(
            "ExpressionDerived", "evil_helper", "Evil Helper", "", "{}", null,
            ExpressionBody: hugeBody, ResultType: "Int");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertHelperNotPersistedAndProcessAlive("evil_helper", "still_alive_a");
    }

    [Fact]
    public async Task Create_ExpressionDerived_with_deeply_recursive_short_body_returns_400_helper_invalid_value()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var deepBody = "1" + string.Concat(Enumerable.Repeat("+1", 1_000));
        var create = new CreateHelperRequest(
            "ExpressionDerived", "deep_helper", "Deep Helper", "", "{}", null,
            ExpressionBody: deepBody, ResultType: "Int");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.Content.ReadFromJsonAsync<HelperErrorResponse>();
        error!.ErrorCode.Should().Be("helper_invalid_value");
        await AssertHelperNotPersistedAndProcessAlive("deep_helper", "still_alive_b");
    }

    [Fact]
    public async Task Create_ExpressionDerived_without_a_result_type_is_refused()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "ExpressionDerived", "untyped", "Untyped", "false", "{}", null, ExpressionBody: "1 + 1");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<HelperErrorResponse>())!.ErrorCode.Should().Be("helper_invalid_value");
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Collection<Json>")]
    [InlineData("int")]
    [InlineData("Collection<Json?>")]
    public async Task Create_ExpressionDerived_with_a_term_that_is_not_a_result_type_is_refused(string resultType)
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "ExpressionDerived", "bad_term", "Bad term", "0", "{}", null, ExpressionBody: "1 + 1", ResultType: resultType);

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Create_ExpressionDerived_whose_expression_is_not_the_declared_term_is_refused()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "ExpressionDerived", "off_term", "Off term", "false", "{}", null,
            ExpressionBody: "1 + 1", ResultType: "Boolean");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("expression-result-type-mismatch");
    }

    [Theory]
    [InlineData("${device.nowhere.sensor.temperature} > 1")]
    [InlineData("1 == \"a\"")]
    [InlineData("${helper.not_there}")]
    public async Task Create_ExpressionDerived_whose_expression_does_not_type_is_refused(string body)
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest(
            "ExpressionDerived", "untypable", "Untypable", "false", "{}", null, ExpressionBody: body, ResultType: "Boolean");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<HelperErrorResponse>())!.ErrorCode.Should().Be("helper_invalid_value");
    }

    [Fact]
    public async Task A_value_helper_with_a_result_type_is_refused()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "flag", "Flag", "false", "{}", null, ResultType: "Boolean");

        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_expression_helper_keeps_its_result_type_and_an_update_cannot_change_it()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var create = new CreateHelperRequest(
            "ExpressionDerived", "typed", "Typed", "0", "{}", null, ExpressionBody: "1 + 1", ResultType: "Int");
        var created = await (await _client.PostAsJsonAsync("api/helpers", create)).Content.ReadFromJsonAsync<HelperDto>();
        created!.ResultType.Should().Be("Int");

        var same = await _client.PutAsJsonAsync(
            $"api/helpers/{created.Id}", new UpdateHelperRequest("Typed again", null, ResultType: "Int"));
        var changed = await _client.PutAsJsonAsync(
            $"api/helpers/{created.Id}", new UpdateHelperRequest("Typed again", null, ResultType: "Number"));

        same.StatusCode.Should().Be(HttpStatusCode.OK);
        (await same.Content.ReadFromJsonAsync<HelperDto>())!.ResultType.Should().Be("Int");
        changed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task AssertHelperNotPersistedAndProcessAlive(string rejectedName, string benignName)
    {
        var listResponse = await _client.GetAsync("api/helpers");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var helpers = await listResponse.Content.ReadFromJsonAsync<List<HelperDto>>();
        helpers!.Should().NotContain(h => h.Name == rejectedName);

        var benign = new CreateHelperRequest("Boolean", benignName, "Still Alive", "true", "{}", null);
        var benignResponse = await _client.PostAsJsonAsync("api/helpers", benign);
        benignResponse.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Increment_non_counter_returns_400_not_a_counter()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "my_bool", "My Bool", "false", "{}", null);
        var createResponse = await _client.PostAsJsonAsync("api/helpers", create);
        var dto = await createResponse.Content.ReadFromJsonAsync<HelperDto>();

        var incrementResponse = await _client.PostAsJsonAsync(
            $"api/helpers/{dto!.Id}/increment",
            new IncrementHelperRequest(1L));

        incrementResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await incrementResponse.Content.ReadFromJsonAsync<HelperErrorResponse>();
        error!.ErrorCode.Should().Be("not_a_counter");
    }

    [Fact]
    public async Task List_filters_by_attached_device()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        var pluginId = await _factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var deviceId = await _factory.CreateLogicalDeviceAsync("Light", "Kitchen Light", null, pluginId, "ext-1");

        await _client.PostAsJsonAsync("api/helpers",
            new CreateHelperRequest("Boolean", "global_flag", "Global Flag", "false", "{}", null));

        await _client.PostAsJsonAsync("api/helpers",
            new CreateHelperRequest("Boolean", "device_flag", "Device Flag", "false", "{}", deviceId));

        var listResponse = await _client.GetAsync($"api/helpers?deviceId={deviceId}");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await listResponse.Content.ReadFromJsonAsync<HelperDto[]>();
        list.Should().HaveCount(1);
        list![0].Name.Should().Be("device_flag");
        list[0].AttachedToLogicalDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task Create_invalid_name_format_returns_400()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var create = new CreateHelperRequest("Boolean", "Invalid Name With Spaces", "My Helper", "false", "{}", null);
        var response = await _client.PostAsJsonAsync("api/helpers", create);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await response.Content.ReadFromJsonAsync<HelperErrorResponse>();
        error!.ErrorCode.Should().Be("helper_invalid_name");
    }

    [Fact]
    public async Task Get_unknown_helper_returns_404()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();

        var response = await _client.GetAsync($"api/helpers/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
