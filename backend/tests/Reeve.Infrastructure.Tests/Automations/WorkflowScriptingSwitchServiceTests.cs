using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowScriptingSwitchServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly string ScriptDefinition = JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "script", blockTypeId = "CSharpScript", position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } },
        },
        edges = Array.Empty<object>(),
    });

    private static ReeveDbContext NewDb() => new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private static WorkflowService ServiceOver(ReeveDbContext db, IDeploymentCapabilities capabilities)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var blocks = new WorkflowBlockRegistry([], [], true);
        return new WorkflowService(
            db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks),
            clock, blocks, new TriggerPluginRegistry([], []), Substitute.For<IAuditWriter>(),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), Substitute.For<Reeve.Cluster.IChangeLog>(),
            capabilities);
    }

    private static readonly IDeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CSharpScripting);

    [Fact]
    public async Task A_create_of_a_workflow_with_a_script_node_is_refused_and_names_the_switch()
    {
        using var db = NewDb();
        var service = ServiceOver(db, Off);

        var create = () => service.CreateWorkflowAsync(Guid.NewGuid(), new CreateWorkflowRequest("Scripted", null, ScriptDefinition, null, null));

        (await create.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Setting.Should().Be(CapabilitySwitches.CSharpScripting.Setting);
        (await db.WorkflowStore().Workflows.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_of_a_workflow_the_caller_does_not_own_is_not_found_and_not_answered_with_the_switch()
    {
        using var db = NewDb();
        var service = ServiceOver(db, Off);

        var update = () => service.UpdateWorkflowAsync(Guid.NewGuid(), Guid.NewGuid(), new UpdateWorkflowRequest("Scripted", null, ScriptDefinition, null, null));

        await update.Should().ThrowAsync<WorkflowNotFoundException>();
    }

    [Fact]
    public async Task An_import_of_a_workflow_with_a_script_node_is_refused_with_the_switch_and_not_as_a_missing_block_type()
    {
        using var db = NewDb();
        var service = ServiceOver(db, Off);
        var definition = new WorkflowExportDto("1.0", Now, "Scripted", null, ScriptDefinition, null, null);

        var import = () => service.ImportWorkflowAsync(Guid.NewGuid(), new WorkflowImportRequest(definition, null, null, null, null));

        (await import.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
    }

    private static string BlueprintContent() => JsonSerializer.Serialize(new
    {
        schemaVersion = "1",
        exportedAtUtc = "2026-05-01T00:00:00+00:00",
        name = "Scripted",
        description = (string?)null,
        definitionJson = ScriptDefinition,
    });

    private static Task<Reeve.Infrastructure.Blueprints.BlueprintGatedContent> GateAsync(
        Reeve.Application.Authorization.IAuthorizationService authorization) =>
        new Reeve.Infrastructure.Blueprints.BlueprintScriptGate(
            authorization, Substitute.For<IAuditWriter>(), Off, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true))
            .GateContentAsync(
                new Reeve.Infrastructure.Blueprints.BlueprintGateRequest(
                    Guid.NewGuid(), "scripted-bp", Reeve.Domain.Entities.BlueprintTrustLevel.Verified, ApproveScripts: true, "blueprint-install"),
                1_000_000, isTampered: false, BlueprintContent(), CancellationToken.None);

    [Fact]
    public async Task A_blueprint_with_a_script_node_is_refused_for_a_caller_who_may_script()
    {
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>([Reeve.Domain.Permissions.PermissionCodes.WorkflowsScripting]));

        var gate = () => GateAsync(authorization);

        (await gate.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
    }

    [Fact]
    public async Task A_blueprint_with_a_script_node_is_refused_for_a_caller_who_may_not_script_by_the_permission_first()
    {
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new HashSet<string>());

        var gate = () => GateAsync(authorization);

        await gate.Should().ThrowAsync<WorkflowScriptingPermissionException>();
    }

    [Fact]
    public async Task A_blueprint_without_a_script_node_passes_the_gate_while_scripting_is_off()
    {
        var content = JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Plain",
            description = (string?)null,
            definitionJson = JsonSerializer.Serialize(new { nodes = Array.Empty<object>(), edges = Array.Empty<object>() }),
        });

        var gated = await new Reeve.Infrastructure.Blueprints.BlueprintScriptGate(
                Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Substitute.For<IAuditWriter>(), Off,
                new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true))
            .GateContentAsync(
                new Reeve.Infrastructure.Blueprints.BlueprintGateRequest(
                    Guid.NewGuid(), "plain-bp", Reeve.Domain.Entities.BlueprintTrustLevel.Verified, ApproveScripts: false, "blueprint-install"),
                1_000_000, isTampered: false, content, CancellationToken.None);

        gated.HasCSharp.Should().BeFalse();
    }
}
