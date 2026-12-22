#pragma warning disable RWMACHINE001
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

file sealed class BoundedWaitBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "TestBoundedWait";
    public string DisplayName => "Bounded wait";
    public string Description => "Test block";
    public string Category => "Test";
    public bool CanSuspend => true;
    public string? WaitBoundFrom => "Bound";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new BlockPortDefinition("Bound", "Bound", PortValueType.Int, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
        [new BlockConfigFieldDefinition("Bound", "Bound", ConfigFieldType.Number, Required: false)];
    public IWorkflowBlockPlugin Create() => throw new NotImplementedException();
}

[Collection("InfrastructureIntegration")]
public sealed class CalleeRunPolicyTests : IAsyncLifetime
{
    private const string Policy = """{"maxAttempts":3}""";

    private static readonly DateTimeOffset Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly WorkflowBlockRegistry blocks = new([new SubWorkflowBlockFactory(), new BoundedWaitBlockFactory()], [], true);
    private readonly Guid userId = Guid.NewGuid();
    private ReeveDbContext db = null!;
    private ServiceProvider services = null!;
    private ReeveWorkflowNodeValidator validator = null!;
    private WorkflowService service = null!;

    public async ValueTask InitializeAsync()
    {
        db = TestDbContextFactory.Create($"callee-policy-{Guid.NewGuid():N}");
        await db.SeedUserAsync(userId);
        var connection = db.Database.GetConnectionString()!;
        services = new ServiceCollection()
            .AddDbContext<WorkflowDbContext>(options => options.UseNpgsql(connection))
            .BuildServiceProvider();
        validator = new ReeveWorkflowNodeValidator(services.GetRequiredService<IServiceScopeFactory>());

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var secrets = new WorkflowDefinitionSecrets(blocks, null);
        var editor = new ReeveWorkflow.Editor.WorkflowEditor(
            db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db),
            TestWorkflowEngine.CompilerOver(db.WorkflowStore(), blocks), secrets, blocks: blocks, nodeValidator: validator);
        service = new WorkflowService(
            db, db.WorkflowStore(), editor, WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new([], []),
            Substitute.For<IAuditWriter>(), Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(),
            secrets, Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        await db.DisposeAsync();
    }

    [Theory]
    [InlineData(60, null)]
    [InlineData(null, Policy)]
    public async Task Setting_a_run_policy_on_a_called_workflow_is_refused_naming_the_caller(int? timeout, string? retry)
    {
        var callee = await SeedAsync("Callee", SeededWorkflow.StartOnly);
        await SeedAsync("Morning routine", Calling(callee));

        var update = () => UpdateAsync(callee, "Callee", SeededWorkflow.StartOnly, timeout, retry, publish: true);

        var refusal = (await update.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which;
        refusal.Code.Should().Be(MachineLinkRules.CalleeRunPolicy);
        refusal.Message.Should().Contain("'Morning routine'");
        var stored = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(workflow => workflow.Id == callee);
        stored.ExecutionTimeoutSeconds.Should().BeNull();
        stored.RetryPolicyJson.Should().BeNull();
    }

    [Fact]
    public async Task Adding_a_call_to_a_workflow_with_a_run_policy_saves_a_draft_with_the_finding_and_does_not_publish()
    {
        var callee = await SeedAsync("Callee", SeededWorkflow.StartOnly, timeout: 60);
        var caller = await SeedAsync("Caller", SeededWorkflow.StartOnly);

        var saved = await UpdateAsync(caller, "Caller", Calling(callee), null, null, publish: false);
        var publishing = await UpdateAsync(caller, "Caller", Calling(callee), null, null, publish: true);
        var publish = () => service.PublishWorkflowAsync(userId, caller);

        saved.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(MachineLinkRules.CalleeRunPolicy);
        publishing.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(MachineLinkRules.CalleeRunPolicy);
        await publish.Should().ThrowAsync<Exception>().Where(refused => refused.Message.Contains(callee.ToString()));
        (await CurrentDefinitionAsync(caller)).Should().NotContain(callee.ToString());
    }

    [Fact]
    public async Task An_unrelated_edit_of_a_workflow_already_calling_a_policy_bearing_one_publishes_and_shows_the_finding()
    {
        var callee = await SeedAsync("Callee", SeededWorkflow.StartOnly, timeout: 60);
        var caller = await SeedAsync("Caller", Calling(callee));

        var response = await UpdateAsync(caller, "Renamed", Calling(callee, "again"), null, null, publish: true);

        response.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(MachineLinkRules.CalleeRunPolicy);
        (await CurrentDefinitionAsync(caller)).Should().Contain("again");
    }

    [Fact]
    public async Task An_edit_that_keeps_or_removes_the_policy_of_a_called_workflow_saves_and_one_that_changes_it_is_refused()
    {
        var callee = await SeedAsync("Callee", SeededWorkflow.StartOnly, timeout: 60);
        await SeedAsync("Caller", Calling(callee));

        var kept = await UpdateAsync(callee, "Renamed", SeededWorkflow.StartOnly, 60, null, publish: true);
        var raise = () => UpdateAsync(callee, "Renamed", SeededWorkflow.StartOnly, 120, null, publish: true);
        var swap = () => UpdateAsync(callee, "Renamed", SeededWorkflow.StartOnly, null, Policy, publish: true);
        await raise.Should().ThrowAsync<WorkflowSaveRefusedException>();
        await swap.Should().ThrowAsync<WorkflowSaveRefusedException>();
        var removed = await UpdateAsync(callee, "Renamed", SeededWorkflow.StartOnly, null, null, publish: true);

        kept.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(MachineLinkRules.CalleeRunPolicy);
        removed.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_is_not_judged_by_the_callee_run_policy()
    {
        var callee = await SeedAsync("Callee", SeededWorkflow.StartOnly, timeout: 60);

        Task<IReadOnlyList<WorkflowValidationFinding>> Judge(WorkflowValidationPhase phase) => validator.ValidateAsync(
            new WorkflowNodeValidationRequest(Guid.NewGuid(), Guid.NewGuid(), phase,
            [
                new WorkflowNodeToValidate(
                    CanvasPath.Root, "call", "SubWorkflow",
                    new Dictionary<string, JsonElement> { ["WorkflowId"] = JsonSerializer.SerializeToElement(callee.ToString()) },
                    new Dictionary<string, WorkflowNodeLiteral>(), new Dictionary<string, string>()),
            ]), CancellationToken.None).AsTask();

        (await Judge(WorkflowValidationPhase.Admission)).Should().BeEmpty();
        (await Judge(WorkflowValidationPhase.Publish)).Should().ContainSingle().Which.NodeId.Should().Be("call");
    }

    [Fact]
    public async Task A_wait_block_without_its_bound_is_reported_and_refused_and_passes_with_it()
    {
        var workflow = await SeedAsync("Waiting", SeededWorkflow.StartOnly);

        var saved = await UpdateAsync(workflow, "Waiting", Waiting(bound: null), null, null, publish: false);
        var publish = () => service.PublishWorkflowAsync(userId, workflow);
        await publish.Should().ThrowAsync<Exception>().Where(refused => refused.Message.Contains("wait bound"));
        var bounded = await UpdateAsync(workflow, "Waiting", Waiting(bound: 5), null, null, publish: true);

        saved.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be(CompilationRules.WaitBoundRequired);
        bounded.Diagnostics.Should().BeEmpty();
        (await CurrentDefinitionAsync(workflow)).Should().Contain("TestBoundedWait");
    }

    private Task<UpdateWorkflowResponse> UpdateAsync(
        Guid workflowId, string name, string definition, int? timeout, string? retry, bool publish) =>
        service.UpdateWorkflowAsync(userId, workflowId, new UpdateWorkflowRequest(
            name, null, definition, null, null, ExecutionTimeoutSeconds: timeout, RetryPolicyJson: retry, AutoPublish: publish));

    private async Task<string> CurrentDefinitionAsync(Guid workflowId) => (await db.WorkflowStore().Workflows.AsNoTracking()
        .Where(workflow => workflow.Id == workflowId)
        .Select(workflow => workflow.CurrentVersion!.DefinitionJson)
        .SingleAsync())!;

    private async Task<Guid> SeedAsync(string name, string definition, int? timeout = null)
    {
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, executionTimeoutSeconds: timeout);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private static string Calling(Guid callee, string node = "call") => Graph(
        node, "SubWorkflow", new Dictionary<string, object> { ["WorkflowId"] = callee.ToString() });

    private static string Waiting(int? bound) => Graph(
        "wait", "TestBoundedWait", bound is { } value ? new Dictionary<string, object> { ["Bound"] = value } : []);

    private static string Graph(string node, string blockTypeId, Dictionary<string, object> configuration) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "__workflow_input__", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = node, blockTypeId, position = new { x = 100, y = 0 }, configuration },
        },
        edges = new[] { new { id = "e", sourceNodeId = "__workflow_input__", targetNodeId = node, mappings = new { } } },
    });
}
