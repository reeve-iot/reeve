using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowServiceFolderMetadataTests : IDisposable
{
    private const string Definition = "{\"nodes\":[],\"edges\":[]}";

    private readonly DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Guid userId = Guid.NewGuid();
    private readonly ReeveDbContext db;
    private readonly Editor.IWorkflowEditor editor = Substitute.For<Editor.IWorkflowEditor>();
    private readonly WorkflowService sut;

    public WorkflowServiceFolderMetadataTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Timeout=1")
            .Options);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        var blocks = new WorkflowBlockRegistry([], [], true);
        sut = new WorkflowService(db, db.WorkflowStore(), editor, WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(), Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    public void Dispose() => db.Dispose();

    public static TheoryData<Dictionary<string, string>, string> RefusedMetadata => new()
    {
        { new() { ["colour"] = "red" }, WorkflowFolderRefusalCodes.KeyRefused },
        { new() { ["FolderId"] = "5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001" }, WorkflowFolderRefusalCodes.KeyRefused },
        { new() { ["folderId"] = "5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001", ["colour"] = "red" }, WorkflowFolderRefusalCodes.KeyRefused },
        { new() { ["folderId"] = "not-a-folder" }, WorkflowFolderRefusalCodes.FolderMalformed },
        { new() { ["folderId"] = "" }, WorkflowFolderRefusalCodes.FolderMalformed },
        { new() { ["folderId"] = "5f0f1c5277c84a62a1f26f3f9bb0a001" }, WorkflowFolderRefusalCodes.FolderMalformed },
        { new() { ["folderId"] = "{5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001}" }, WorkflowFolderRefusalCodes.FolderMalformed },
        { new() { ["folderId"] = " 5f0f1c52-77c8-4a62-a1f2-6f3f9bb0a001" }, WorkflowFolderRefusalCodes.FolderMalformed },
        { new() { ["folderId"] = null! }, WorkflowFolderRefusalCodes.FolderMalformed },
    };

    [Theory]
    [MemberData(nameof(RefusedMetadata))]
    public async Task A_save_naming_anything_but_one_folder_id_is_refused_with_a_code_and_reaches_no_editor(
        Dictionary<string, string> metadata, string code)
    {
        var act = () => sut.CreateWorkflowAsync(userId, new CreateWorkflowRequest("W", null, Definition, null, null, metadata));

        (await act.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be(code);
        await editor.DidNotReceiveWithAnyArgs().CreateAsync(default, default!, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_null_and_an_empty_map_both_store_no_folder(bool empty)
    {
        Editor.CreateWorkflowRequest? seen = null;
        editor.CreateAsync(userId, Arg.Do<Editor.CreateWorkflowRequest>(request => seen = request), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new InvalidOperationException("stop before the database write"));

        var act = () => sut.CreateWorkflowAsync(userId, new CreateWorkflowRequest("W", null, Definition, null, null, empty ? new Dictionary<string, string>() : null));

        await act.Should().ThrowAsync<InvalidOperationException>();
        seen.Should().NotBeNull();
        seen!.HostMetadata.Should().BeNull();
    }

    [Fact]
    public async Task A_folder_the_lock_finds_gone_is_refused_like_one_that_never_existed()
    {
        editor.CreateAsync(userId, Arg.Any<Editor.CreateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns<Editor.WorkflowEditResult>(_ => throw new AutomationFolderNotFoundException(Guid.NewGuid()));

        var create = () => sut.CreateWorkflowAsync(userId, new CreateWorkflowRequest("W", null, Definition, null, null));

        (await create.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be(WorkflowFolderRefusalCodes.FolderNotFound);
    }
}
