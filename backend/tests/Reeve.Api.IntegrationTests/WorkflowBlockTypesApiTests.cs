using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowBlockTypesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowBlockTypesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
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
    public async Task BlockCatalogue_contains_WaitForTrigger_in_ControlFlow_category()
    {
        var response = await client.GetAsync("api/workflow-blocks");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var blockTypes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowBlockTypeResponse>>();
        blockTypes.Should().NotBeNull();

        var waitForTrigger = blockTypes!.SingleOrDefault(b => b.BlockTypeId == "WaitForTrigger");
        waitForTrigger.Should().NotBeNull("WaitForTrigger must be in block catalogue");
        waitForTrigger!.Category.Should().Be("Control Flow");
    }

    [Fact]
    public async Task BlockCatalogue_contains_WaitTemplate_in_ControlFlow_category()
    {
        var response = await client.GetAsync("api/workflow-blocks");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var blockTypes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowBlockTypeResponse>>();
        blockTypes.Should().NotBeNull();

        var waitTemplate = blockTypes!.SingleOrDefault(b => b.BlockTypeId == "WaitTemplate");
        waitTemplate.Should().NotBeNull("WaitTemplate must be in block catalogue");
        waitTemplate!.Category.Should().Be("Control Flow");
    }

    [Fact]
    public async Task WaitForTrigger_block_is_discoverable_via_block_types_endpoint()
    {
        var response = await client.GetAsync("api/workflow-blocks");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var blockTypes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowBlockTypeResponse>>();
        var waitForTrigger = blockTypes!.SingleOrDefault(b => b.BlockTypeId == "WaitForTrigger");

        waitForTrigger.Should().NotBeNull();
        waitForTrigger!.DisplayName.Should().Be("Wait For Trigger");
        waitForTrigger.ConfigurationSchema.Should().NotBeNull();
    }

    [Fact]
    public async Task WaitTemplate_block_is_discoverable_via_block_types_endpoint()
    {
        var response = await client.GetAsync("api/workflow-blocks");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var blockTypes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowBlockTypeResponse>>();
        var waitTemplate = blockTypes!.SingleOrDefault(b => b.BlockTypeId == "WaitTemplate");

        waitTemplate.Should().NotBeNull();
        waitTemplate!.DisplayName.Should().Be("Wait For Template");
        waitTemplate.ConfigurationSchema.Should().Contain(f => f.Name == "Expression");
        waitTemplate.ConfigurationSchema.Should().Contain(f => f.Name == "TimeoutSeconds");
        waitTemplate.ConfigurationSchema.Should().Contain(f => f.Name == "PollIntervalSecondsOverride");
    }

    private sealed class UndescribableBlockFactory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs =>
            throw new InvalidProgramException("Common Language Runtime detected an invalid program.");
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Fact]
    public async Task BlockCatalogue_answers_although_an_installed_block_cannot_describe_itself()
    {
        var registry = factory.Services.GetRequiredService<WorkflowBlockRegistry>();
        try
        {
            registry.ReplaceOwnedBlocks("stale.sdk.block", [new UndescribableBlockFactory("stale.sdk.block")]);

            var response = await client.GetAsync("api/workflow-blocks");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var blockTypes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<WorkflowBlockTypeResponse>>();
            blockTypes.Should().NotBeEmpty("the blocks that can be described are still the catalogue")
                .And.NotContain(b => b.BlockTypeId == "stale.sdk.block");
        }
        finally
        {
            registry.RemoveOwnedBlocks("stale.sdk.block", ["stale.sdk.block"]);
        }
    }
}
