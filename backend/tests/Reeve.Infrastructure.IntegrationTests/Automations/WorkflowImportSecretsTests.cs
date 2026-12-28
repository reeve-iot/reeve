using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Xunit;
using static Reeve.Infrastructure.IntegrationTests.Automations.ImportSecretsRig;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowImportSecretsTests
{
    private static WorkflowImportRequest Import(string name, string definition, Guid? folderId = null) =>
        new(Export(name, definition), OverrideName: null, FolderId: folderId, DeviceIdMapping: null, RoomIdMapping: null);

    private static DroppedWorkflowSecretResponse Site(string key, string reason) =>
        new(string.Empty, "http1", "Headers", key, null, reason);

    [Fact]
    public async Task A_masked_and_a_foreign_protected_header_are_left_out_and_reported_and_the_workflow_is_imported()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_masked_and_a_foreign_protected_header_are_left_out_and_reported_and_the_workflow_is_imported));
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "***", ["X-Token"] = "enc:minted-for-another-workflow", ["X-Plain"] = "yes",
        };

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId, Import("Imported", HttpDefinition(headers)));

        answer.DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "masked"), Site("X-Token", "foreign-protected")]);
        answer.VersionPublished.Should().BeTrue("a drop is not a refusal");
        (await rig.StoredHeadersAsync(answer.Workflow.Id)).Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
    }

    [Fact]
    public async Task A_reference_the_user_may_bind_is_carried_and_its_binding_audited()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_reference_the_user_may_bind_is_carried_and_its_binding_audited));

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            Import("Imported", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference })));

        answer.DroppedSecrets.Should().BeEmpty();
        (await rig.StoredHeadersAsync(answer.Workflow.Id)).Should().Equal(new Dictionary<string, string> { ["X-Ref"] = Reference });
        rig.SecretRows().Should().Equal(("secrets.bind", Reference));
    }

    [Fact]
    public async Task A_reference_that_admission_refuses_is_left_out_and_reported_with_the_hosts_reason_and_nothing_is_bound()
    {
        using var rig = await ImportSecretsRig.CreateAsync(
            nameof(A_reference_that_admission_refuses_is_left_out_and_reported_with_the_hosts_reason_and_nothing_is_bound), new SecretPolicy(MayBind: false));

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            Import("Imported", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference, ["X-Plain"] = "yes" })));

        answer.DroppedSecrets.Should().BeEquivalentTo([Site("X-Ref", "reference-refused: " + TestCodec.RefusedBind)]);
        (await rig.StoredHeadersAsync(answer.Workflow.Id)).Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
        rig.SecretRows().Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_rule_value_is_protected_for_the_new_workflow_and_never_stored_in_clear()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_name_rule_value_is_protected_for_the_new_workflow_and_never_stored_in_clear));

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            Import("Imported", HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "Bearer template-token" })));

        answer.DroppedSecrets.Should().BeEmpty();
        var stored = (await rig.StoredHeadersAsync(answer.Workflow.Id))!["Authorization"];
        stored.Should().StartWith("enc:" + answer.Workflow.Id.ToString("N")).And.NotContain("template-token");
    }

    [Fact]
    public async Task A_name_rule_value_the_host_refuses_to_protect_is_left_out_and_reported_not_stored_in_clear()
    {
        using var rig = await ImportSecretsRig.CreateAsync(
            nameof(A_name_rule_value_the_host_refuses_to_protect_is_left_out_and_reported_not_stored_in_clear), new SecretPolicy(ProtectRefuses: true));

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            Import("Imported", HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "Bearer template-token", ["X-Plain"] = "yes" })));

        answer.DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "protect-refused: " + TestCodec.RefusedProtect)]);
        (await rig.StoredHeadersAsync(answer.Workflow.Id)).Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
    }

    [Fact]
    public async Task A_header_name_that_is_no_field_name_still_refuses_the_import_as_a_definition_that_does_not_compile_and_stores_nothing()
    {
        using var rig = await ImportSecretsRig.CreateAsync(
            nameof(A_header_name_that_is_no_field_name_still_refuses_the_import_as_a_definition_that_does_not_compile_and_stores_nothing));

        var act = async () => await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            Import("Imported", HttpDefinition(new Dictionary<string, string> { ["bad name"] = "x" })));

        (await act.Should().ThrowAsync<ReeveWorkflow.Core.Compilation.WorkflowDoesNotCompileException>())
            .Which.Diagnostics.Should().Contain(d => d.RuleId == "secret-input-key-invalid");
        (await rig.Workflows.GetWorkflowsAsync(rig.UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_masked_header_sent_to_create_by_a_plugin_is_an_edit_and_is_refused_naming_nothing_stored()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_masked_header_sent_to_create_by_a_plugin_is_an_edit_and_is_refused_naming_nothing_stored));

        var act = async () => await rig.Workflows.CreateWorkflowAsync(rig.UserId, new CreateWorkflowRequest(
            "Created", null, HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "***" }), null, null));

        (await act.Should().ThrowAsync<WorkflowSaveRefusedException>()).Which.Code.Should().Be("secret-value-unmatched");
        (await rig.Workflows.GetWorkflowsAsync(rig.UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Export_and_the_script_hosts_read_show_stars_for_a_protected_entry_and_the_reference_as_written()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(Export_and_the_script_hosts_read_show_stars_for_a_protected_entry_and_the_reference_as_written));
        var created = await rig.Workflows.CreateWorkflowAsync(rig.UserId, new CreateWorkflowRequest(
            "Source", null, HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "Bearer source-token", ["X-Ref"] = Reference }), null, null));
        (await rig.StoredHeadersAsync(created.Workflow.Id))!["Authorization"].Should().StartWith("enc:", "the premise: the stored entry is protected");

        var exported = await rig.Workflows.ExportWorkflowAsync(rig.UserId, created.Workflow.Id);
        var read = await rig.Workflows.GetWorkflowAsync(rig.UserId, created.Workflow.Id);

        foreach (var text in new[] { exported.DefinitionJson, read.DefinitionJson })
            HeadersOf(text).Should().Equal(new Dictionary<string, string> { ["Authorization"] = "***", ["X-Ref"] = Reference });
    }

    [Fact]
    public async Task An_exported_workflow_imports_without_its_masked_header_and_reports_the_site_and_keeps_the_reference()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(An_exported_workflow_imports_without_its_masked_header_and_reports_the_site_and_keeps_the_reference));
        var created = await rig.Workflows.CreateWorkflowAsync(rig.UserId, new CreateWorkflowRequest(
            "Source", null, HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "Bearer source-token", ["X-Ref"] = Reference }), null, null));
        var exported = await rig.Workflows.ExportWorkflowAsync(rig.UserId, created.Workflow.Id);

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId,
            new WorkflowImportRequest(exported, "Copy", null, null, null));

        answer.DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "masked")]);
        (await rig.StoredHeadersAsync(answer.Workflow.Id)).Should().Equal(new Dictionary<string, string> { ["X-Ref"] = Reference });
    }

    [Fact]
    public async Task A_block_name_survives_save_publish_reopen_export_and_import()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_block_name_survives_save_publish_reopen_export_and_import));
        var definition = HttpDefinition(null);
        var created = await rig.Workflows.CreateWorkflowAsync(rig.UserId, new CreateWorkflowRequest("Source", null, definition, null, null));
        await rig.Workflows.UpdateWorkflowAsync(rig.UserId, created.Workflow.Id, new UpdateWorkflowRequest(
            "Source", null, Named(definition, "http1", "Ask the meter"), null, null, AutoPublish: false));

        await rig.Workflows.PublishWorkflowAsync(rig.UserId, created.Workflow.Id);
        var reopened = await rig.Workflows.GetWorkflowAsync(rig.UserId, created.Workflow.Id);
        var exported = await rig.Workflows.ExportWorkflowAsync(rig.UserId, created.Workflow.Id);
        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId, new WorkflowImportRequest(exported, "Copy", null, null, null));
        var copy = await rig.Workflows.GetWorkflowAsync(rig.UserId, answer.Workflow.Id);

        foreach (var text in new[] { reopened.DefinitionJson, exported.DefinitionJson, copy.DefinitionJson })
            NameOf(text, "http1").Should().Be("Ask the meter");
    }

    [Fact]
    public async Task The_folder_key_of_the_host_metadata_keeps_its_case_through_an_import_and_a_later_read()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(The_folder_key_of_the_host_metadata_keeps_its_case_through_an_import_and_a_later_read));
        var folder = new Reeve.Domain.Entities.AutomationFolder(Guid.NewGuid(), "Imports", null, null, rig.UserId, Now);
        rig.Db.AutomationFolders.Add(folder);
        await rig.Db.SaveChangesAsync();

        var answer = await rig.Workflows.ImportWorkflowAsync(rig.UserId, Import("Filed", HttpDefinition(null), folder.Id));
        var read = await rig.Workflows.GetWorkflowAsync(rig.UserId, answer.Workflow.Id);

        var expected = new Dictionary<string, string> { ["folderId"] = folder.Id.ToString("D") };
        answer.Workflow.HostMetadata.Should().Equal(expected);
        read.HostMetadata.Should().Equal(expected);
    }
}
