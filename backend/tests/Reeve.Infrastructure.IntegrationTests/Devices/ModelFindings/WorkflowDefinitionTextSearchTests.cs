using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDefinitionTextSearchTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Rig(ReeveDbContext Db, Guid User);

    private static async Task<Rig> RigAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync($"{name}-{Guid.NewGuid():N}");
        var user = Guid.NewGuid();
        await db.SeedUserAsync(user);
        return new Rig(db, user);
    }

    private static string Naming(Guid device, bool upperCase = false)
    {
        var text = SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "n", blockTypeId = "SetDeviceState", position = new { x = 0, y = 0 }, configuration = new { DeviceId = device.ToString() } } },
            edges = Array.Empty<object>(),
        }));
        return upperCase ? text.Replace(device.ToString(), device.ToString().ToUpperInvariant()) : text;
    }

    private static string Calling(Guid callee, string blockTypeId = "SubWorkflow") => SeededWorkflow.WellFormed(JsonSerializer.Serialize(new
    {
        nodes = new object[] { new { id = "call", blockTypeId, position = new { x = 0, y = 0 }, configuration = new { WorkflowId = callee.ToString() } } },
        edges = Array.Empty<object>(),
    }));

    private static async Task<Workflow> WorkflowAsync(Rig rig, string name, string current, string? draft = null)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, current, null, null, true, rig.User, Now, null);
        await rig.Db.SeedWorkflowAsync(workflow);
        if (draft is null) return workflow;
        var store = rig.Db.WorkflowStore();
        var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, draft, null, null, rig.User, Now);
        store.WorkflowVersions.Add(version);
        await store.SaveChangesAsync();
        workflow.SetDraftVersion(version, Now);
        await store.SaveChangesAsync();
        return workflow;
    }

    private static Task<IReadOnlyList<Guid>> CandidatesAsync(Rig rig, params Guid[] devices) =>
        new WorkflowDraftRewriter(rig.Db, rig.Db.WorkflowStore(), null!).CandidatesAsync(devices, CancellationToken.None);

    [Fact]
    public async Task Draft_candidates_are_the_workflows_whose_draft_names_any_of_the_devices_whatever_the_case()
    {
        var rig = await RigAsync(nameof(Draft_candidates_are_the_workflows_whose_draft_names_any_of_the_devices_whatever_the_case));
        await using var _ = rig.Db;
        var (first, second, absent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var upperCase = await WorkflowAsync(rig, "Upper", Naming(absent), Naming(first, upperCase: true));
        var other = await WorkflowAsync(rig, "Other", Naming(absent), Naming(second));
        await WorkflowAsync(rig, "Published only", Naming(first));
        await WorkflowAsync(rig, "Unrelated", Naming(absent), Naming(absent));
        await WorkflowAsync(rig, "Published names it", Naming(first), Naming(absent));

        (await CandidatesAsync(rig, first)).Should().Equal(upperCase.Id);
        (await CandidatesAsync(rig, first, second)).Should().BeEquivalentTo([upperCase.Id, other.Id]);
        (await CandidatesAsync(rig, Guid.NewGuid())).Should().BeEmpty("a draft names only the devices it holds, and a published version is not searched");
    }

    [Fact]
    public async Task The_versions_naming_a_device_are_the_current_ones_only_whatever_the_case()
    {
        var rig = await RigAsync(nameof(The_versions_naming_a_device_are_the_current_ones_only_whatever_the_case));
        await using var _ = rig.Db;
        var (device, other) = (Guid.NewGuid(), Guid.NewGuid());
        var current = await WorkflowAsync(rig, "Current", Naming(device, upperCase: true));
        await WorkflowAsync(rig, "Draft names it", Naming(other), Naming(device));
        var unrelated = await WorkflowAsync(rig, "Unrelated", Naming(other));
        var store = rig.Db.WorkflowStore();
        store.WorkflowVersions.Add(new WorkflowVersion(Guid.NewGuid(), unrelated.Id, 0, Naming(device), null, null, rig.User, Now));
        await store.SaveChangesAsync();

        var found = await CurrentWorkflowVersions.MentioningAsync(store, device, CancellationToken.None);

        found.Should().ContainSingle().Which.WorkflowId.Should().Be(current.Id);
        found.Single().DefinitionJson.Should().Contain(device.ToString().ToUpperInvariant());
    }

    [Fact]
    public async Task The_closure_lookup_reads_the_workflows_whose_current_version_calls_another_whatever_the_case()
    {
        var rig = await RigAsync(nameof(The_closure_lookup_reads_the_workflows_whose_current_version_calls_another_whatever_the_case));
        await using var _ = rig.Db;
        var callee = await WorkflowAsync(rig, "Callee", Naming(Guid.NewGuid()));
        var caller = await WorkflowAsync(rig, "Caller", Calling(callee.Id));
        var draftCalls = await WorkflowAsync(rig, "Draft calls", Naming(Guid.NewGuid()), Calling(callee.Id));
        var lowerCase = await WorkflowAsync(rig, "Lower case", Calling(callee.Id, "subworkflow"));

        var lookup = await WorkflowClosureLookup.LoadAsync(rig.Db, CancellationToken.None);

        lookup.Of(caller.Id).Should().Equal(caller.Id, callee.Id);
        lookup.Of(lowerCase.Id).Should().Equal([lowerCase.Id, callee.Id], "the engine reads the block type without regard to case, so the pre-filter must too");
        lookup.Of(draftCalls.Id).Should().Equal([draftCalls.Id], "only the current version is read");
        lookup.Of(callee.Id).Should().Equal([callee.Id]);
    }

    [Fact]
    public async Task The_closure_lookup_sees_a_definition_written_in_the_callers_open_transaction_and_not_after_it_rolls_back()
    {
        var rig = await RigAsync(nameof(The_closure_lookup_sees_a_definition_written_in_the_callers_open_transaction_and_not_after_it_rolls_back));
        await using var _ = rig.Db;
        var callee = await WorkflowAsync(rig, "Callee", Naming(Guid.NewGuid()));
        var caller = await WorkflowAsync(rig, "Caller", Naming(Guid.NewGuid()));
        var calling = Calling(callee.Id);

        await using (var transaction = await rig.Db.Database.BeginTransactionAsync())
        {
            await rig.Db.ArrangeByHandAsync(() => rig.Db.Database.ExecuteSqlAsync($"""
                UPDATE automation.workflow_versions SET definition_json = {calling}::jsonb
                WHERE id = (SELECT current_version_id FROM automation.workflows WHERE id = {caller.Id})
                """));

            (await WorkflowClosureLookup.LoadAsync(rig.Db, CancellationToken.None)).Of(caller.Id)
                .Should().Equal([caller.Id, callee.Id], "the read is made on the caller's connection, inside its transaction");

            await transaction.RollbackAsync();
        }

        (await WorkflowClosureLookup.LoadAsync(rig.Db, CancellationToken.None)).Of(caller.Id).Should().Equal([caller.Id]);
    }
}
