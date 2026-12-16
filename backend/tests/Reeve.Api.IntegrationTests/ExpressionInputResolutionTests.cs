using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Expressions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ExpressionInputResolutionTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly ITestOutputHelper output;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public ExpressionInputResolutionTests(ReeveApiFactory factory, ITestOutputHelper output)
    {
        this.factory = factory;
        this.output = output;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task ExpressionPreview_SimpleArithmetic_Returns_Result()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new PreviewExpressionRequest("expr:1+1", "global");
        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();

        result!.Ok.Should().BeTrue();
        GetNumberValue(result.Value).Should().Be(2.0);
        result.Type.Should().Be("Int");
    }

    [Fact]
    public async Task ExpressionPreview_Evaluates_In_The_Scope_The_Caller_Named()
    {
        await factory.SeedHouseholdMemberAsync();

        var scope = $"workflow:{Guid.NewGuid()}";
        var previews = factory.Services.GetRequiredKeyedService<ExpressionPreviewService>(
            ExpressionPreviewService.LibraryServiceKey);
        var instant = new DateTimeOffset(2001, 9, 9, 1, 46, 40, TimeSpan.Zero);
        previews.SetContext(scope, new ExpressionContext.Builder().Now(instant).LocalNow(instant).Build());

        var scoped = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:${now.year} + 1", scope));
        var global = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:${now.year} + 1", "global"));

        var scopedResult = await scoped.Content.ReadFromJsonAsync<PreviewExpressionResponse>();
        GetNumberValue(scopedResult!.Value).Should().Be(2002.0);

        var globalResult = await global.Content.ReadFromJsonAsync<PreviewExpressionResponse>();
        (globalResult!.Ok && GetNumberValue(globalResult.Value) == 2002.0).Should().BeFalse();
    }

    [Fact]
    public async Task ExpressionPreview_Reads_Now_From_The_Backend_Clock()
    {
        await factory.SeedHouseholdMemberAsync();
        var instant = new DateTimeOffset(2031, 7, 1, 3, 15, 0, TimeSpan.Zero);
        factory.Clock.UtcNow = instant;

        var response = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:${now.epoch}", "global"));

        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();
        result!.Ok.Should().BeTrue();
        GetNumberValue(result.Value).Should().Be(instant.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("workflow:\u0000")]
    [InlineData("global\u202e")]
    [InlineData("global\u200b")]
    public async Task ExpressionPreview_ScopeWithControlOrBidiCharacters_Returns_400(string scope)
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:1+1", scope));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ExpressionPreview_BodyNamingTheScopeTwice_Returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        using var body = new StringContent(
            "{\"expression\":\"expr:1+1\",\"contextScope\":\"global\",\"ContextScope\":\"global\\u0007\"}",
            System.Text.Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/expressions/preview", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ExpressionPreview_OverlongScope_Returns_400()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:1+1", new string('s', 257)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ExpressionPreview_ScopeAtTheLengthBound_Is_Accepted()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:1+1", new string('s', 256)));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ExpressionPreview_MalformedExpression_Returns_Error()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new PreviewExpressionRequest("expr:1 +", "global");
        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();

        result!.Ok.Should().BeFalse();
        result.Error!.Message.Should().NotBeNullOrEmpty();
        result.Error.Position.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task ExpressionPreview_DeeplyNestedFlatChain_Returns_400_And_Does_Not_Crash()
    {
        await factory.SeedHouseholdMemberAsync();

        var hugeExpression = "1" + string.Concat(Enumerable.Repeat("+1", 6000));
        var request = new PreviewExpressionRequest(hugeExpression, "global");

        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var benign = await client.PostAsJsonAsync(
            "api/expressions/preview", new PreviewExpressionRequest("expr:2+2", "global"));
        benign.StatusCode.Should().Be(HttpStatusCode.OK);
        var benignResult = await benign.Content.ReadFromJsonAsync<PreviewExpressionResponse>();
        benignResult!.Ok.Should().BeTrue();
        GetNumberValue(benignResult.Value).Should().Be(4.0);
    }

    [PerformanceFact]
    public async Task ExpressionPreview_Latency_Within_Budget()
    {
        await factory.SeedHouseholdMemberAsync();

        var expressions = new[]
        {
            "expr:1+1",
            "expr:true && false",
            "expr:\"hello\" + \" world\"",
            "expr:min(1, 2, 3)",
            "expr:max(10, 5)",
            "expr:null == null",
            "expr:1 < 2 && 3 < 4",
        };

        await client.PostAsJsonAsync("api/expressions/preview", new PreviewExpressionRequest("expr:1+1", "global"));

        var latencies = new List<long>();

        foreach (var expr in expressions)
        {
            var request = new PreviewExpressionRequest(expr, "global");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var response = await client.PostAsJsonAsync("api/expressions/preview", request);
            sw.Stop();
            latencies.Add(sw.ElapsedMilliseconds);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var p95 = CalculatePercentile(latencies, 95);
        output.WriteLine($"p95 latency: {p95} ms");
        p95.Should().BeLessThan(30, $"p95 latency {p95} ms should be under 30 ms budget");
    }

    [Fact]
    public async Task ExpressionContextSchema_Returns_KnownNamespaces()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/expressions/context-schema?scope=global");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        result!.Namespaces.Should().NotBeNull();
        var names = result.Namespaces.Select(n => n.Name).ToList();
        names.Should().Contain(new[] { "trigger", "now", "helper", "parameter", "previous" });
    }

    [Fact]
    public async Task ExpressionContextSchema_Returns_The_Trigger_Leaves_Of_The_Scoped_Workflow()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("WF with a trigger", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var deviceId = await factory.CreateDeviceAsync("0x0t7leaves", "Button", null, controllable: false);
        var autoResponse = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Auto", null, workflow!.Id, null,
            [new CreateAutomationTriggerRequest("DeviceEvent", $"{{\"deviceId\":\"{deviceId}\"}}")]));
        autoResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow.Id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        var trigger = result!.Namespaces.Single(n => n.Name == "trigger");

        trigger.Children.Should().NotBeNull();
        trigger.Children!.Select(c => c.Name).Should().Contain(new[] { "deviceId", "eventType", "eventId" });

        trigger.Children.Select(c => c.Name).Should().Contain(new[] { "id", "firedAt" });
    }

    [Fact]
    public async Task ExpressionContextSchema_Carries_The_Declared_Description_Of_Each_Trigger_Leaf()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Described WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var deviceId = await factory.CreateDeviceAsync("0x0t7descr", "Button", null, controllable: false);
        var created = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Auto", null, workflow!.Id, null,
            [new CreateAutomationTriggerRequest("DeviceEvent", $"{{\"deviceId\":\"{deviceId}\"}}")]));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow.Id}");
        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        var trigger = result!.Namespaces.Single(n => n.Name == "trigger");
        trigger.Children.Should().NotBeNull();

        var declared = trigger.Children!.Single(c => c.Name == "eventType");
        declared.Description.Should().Be(
            "The event token, e.g. button.singleClick or sceneController.scene.");
        trigger.Children.Single(c => c.Name == "id").Description.Should()
            .Be(TriggerPayloadField.ReservedIdDescription,
                "the sentence a unit test guards against the value's meaning is the one the wire has to carry");
    }

    [Fact]
    public async Task ExpressionContextSchema_Offers_The_Host_Keys_To_A_Workflow_Whose_Trigger_Declares_Nothing()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Cron WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var created = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Nightly", null, workflow!.Id, null,
            [new CreateAutomationTriggerRequest("Cron", "{\"cronExpression\":\"0 12 * * *\"}")]));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var response = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow.Id}");
        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        var trigger = result!.Namespaces.Single(n => n.Name == "trigger");

        trigger.Children.Should().NotBeNull();
        trigger.Children!.Select(c => c.Name).Should().Equal("id", "firedAt");
    }

    [Fact]
    public async Task ExpressionContextSchema_Treats_The_Run_Preview_Scope_As_The_Same_Workflow()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Preview WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var deviceId = await factory.CreateDeviceAsync("0x0t7preview", "Button", null, controllable: false);
        var created = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Auto", null, workflow!.Id, null,
            [new CreateAutomationTriggerRequest("DeviceEvent", $"{{\"deviceId\":\"{deviceId}\"}}")]));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        var plain = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow.Id}");
        var preview = await client.GetAsync(
            $"api/expressions/context-schema?scope=workflow-run-preview:{workflow.Id}");
        preview.StatusCode.Should().Be(HttpStatusCode.OK);

        var plainLeaves = (await plain.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>())!
            .Namespaces.Single(n => n.Name == "trigger").Children;
        var previewLeaves = (await preview.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>())!
            .Namespaces.Single(n => n.Name == "trigger").Children;

        previewLeaves.Should().NotBeNullOrEmpty();
        previewLeaves!.Select(c => c.Name).Should().Equal(plainLeaves!.Select(c => c.Name));
    }

    [Fact]
    public async Task ExpressionContextSchema_Says_Which_Clock_Each_Now_Leaf_Reads()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/expressions/context-schema?scope=global");
        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        var now = result!.Namespaces.Single(n => n.Name == "now");

        var leaves = now.Children!;
        leaves.Single(c => c.Name == "dayofweek").Description.Should().Contain("0 for Sunday");
        leaves.Single(c => c.Name == "epoch").Description.Should().Contain("SECONDS");
        leaves.Where(c => c.Name.StartsWith("local", StringComparison.Ordinal)).Should().NotBeEmpty()
            .And.OnlyContain(c => c.Description!.Contains("household's time zone"),
                "a local field reads the household's zone, and the editor says so beside it");
        leaves.Where(c => c.Name != "epoch" && !c.Name.StartsWith("local", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(c => c.Description!.Contains("UTC"),
                "every other field but epoch, which has no zone, reads UTC, and the editor says so beside it");
    }

    [Fact]
    public async Task ExpressionContextSchema_Leaves_Trigger_Childless_For_A_Workflow_With_No_Automation()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Unbound WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();

        var response = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow!.Id}");
        var result = await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();

        result!.Namespaces.Single(n => n.Name == "trigger").Children.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task ExpressionContextSchema_Does_Not_Confirm_Another_Users_Workflow_Exists()
    {
        await factory.SeedHouseholdMemberAsync();

        var wfResponse = await client.PostAsJsonAsync(
            "api/workflows", new CreateWorkflowRequest("Owner WF", null, SeededWorkflow.StartOnly, null, null));
        var workflow = await wfResponse.Content.ReadCreatedWorkflowAsync();
        var deviceId = await factory.CreateDeviceAsync("0x0t7oracle", "Button", null, controllable: false);
        var created = await client.PostAsJsonAsync("api/automations", new CreateAutomationRequest(
            "Auto", null, workflow!.Id, null,
            [new CreateAutomationTriggerRequest("DeviceEvent", $"{{\"deviceId\":\"{deviceId}\"}}")]));
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        TestAuthHandler.UserId = await factory.CreateUserAsync("someone-else", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserName = "someone-else";

        var foreign = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{workflow.Id}");
        var fabricated = await client.GetAsync($"api/expressions/context-schema?scope=workflow:{Guid.NewGuid()}");

        foreign.StatusCode.Should().Be(HttpStatusCode.OK);
        fabricated.StatusCode.Should().Be(HttpStatusCode.OK);
        var foreignResult = await foreign.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>();
        foreignResult!.Namespaces.Single(n => n.Name == "trigger").Children.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task ExpressionPreview_refuses_a_helper_that_does_not_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new PreviewExpressionRequest("expr:${helper.foo}", "global");
        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();

        result!.Ok.Should().BeFalse("a path the namespace answers No for has no type, so it has no value");
        result.Error!.RuleId.Should().Be("expression-unknown-namespace");
    }

    [Theory]
    [InlineData("expr:123", 123.0, "Int")]
    [InlineData("expr:\"test\"", "test", "String")]
    [InlineData("expr:true", true, "Boolean")]
    [InlineData("expr:null", null, "null")]
    public async Task ExpressionPreview_VariousTypes_ReturnCorrectly(string expr, object? expected, string expectedType)
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new PreviewExpressionRequest(expr, "global");
        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();

        result!.Ok.Should().BeTrue();
        result.Type.Should().Be(expectedType);

        var actual = ExtractValue(result.Value, expectedType);
        actual.Should().Be(expected);
    }

    [Fact]
    public async Task ExpressionPreview_refuses_an_unknown_namespace()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new PreviewExpressionRequest("expr:${nonexistent}", "global");
        var response = await client.PostAsJsonAsync("api/expressions/preview", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PreviewExpressionResponse>();

        result!.Ok.Should().BeFalse("an expression that does not type has no value");
        result.Error!.RuleId.Should().Be("expression-unknown-namespace");
    }

    private static object? ExtractValue(object? raw, string typeName)
    {
        if (raw is null) return null;
        if (raw is JsonElement je)
        {
            return typeName switch
            {
                "Int" => je.GetDouble(),
                "String" => je.GetString(),
                "Boolean" => je.GetBoolean(),
                "null" => null,
                _ => je.ToString(),
            };
        }
        return raw;
    }

    private static double GetNumberValue(object? raw) =>
        raw is JsonElement je ? je.GetDouble() : Convert.ToDouble(raw);

    private static long CalculatePercentile(List<long> values, int percentile)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToList();
        int index = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        return sorted[Math.Max(0, index)];
    }
}

public record PreviewExpressionRequest(string Expression, string ContextScope);

public record PreviewExpressionResponse(
    bool Ok,
    object? Value = null,
    string? Type = null,
    PreviewExpressionError? Error = null
);

public record PreviewExpressionError(string Message, int? Position = null, string? Suggestion = null, string? RuleId = null);

public record ExpressionContextSchemaResponse(
    List<ExpressionContextSchemaNodeDto> Namespaces
);

public record ExpressionContextSchemaNodeDto(
    string Name,
    string Type,
    List<ExpressionContextSchemaNodeDto>? Children,
    string? Description = null
);
