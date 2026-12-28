using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Xunit;
using ReeveWorkflow.Abstractions;
using static Reeve.Infrastructure.IntegrationTests.Automations.ImportSecretsRig;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowBundleSecretsTests
{
    private static DroppedWorkflowSecretResponse Site(string key, string reason) =>
        new(string.Empty, "http1", "Headers", key, null, reason);

    private static (byte[] Zip, BundleImportRequest Request) Bundle(
        IReadOnlyDictionary<string, WorkflowExportDto> workflows, IReadOnlyList<BundleManifestItem> items, Guid? folderId = null)
    {
        var manifest = new BundleManifest("1.0", "Bundle", null, null, null, Now, [], items, []);
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "manifest.json", JsonSerializer.Serialize(manifest, Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire));
            foreach (var (slug, export) in workflows)
                Write(zip, $"workflows/{slug}.json", JsonSerializer.Serialize(export, Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire));
        }

        return (memory.ToArray(), new BundleImportRequest(manifest, workflows, new Dictionary<string, SceneExportDto>(), null, null, null, null, folderId));
    }

    private static void Write(ZipArchive zip, string path, string content)
    {
        using var stream = zip.CreateEntry(path).Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    private static BundleManifestItem Item(string slug, Guid? sourceId = null) => new(slug, slug, null, sourceId);

    [Fact]
    public async Task Each_workflows_drops_are_its_own_entry_and_a_secret_does_not_fail_the_bundle()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(Each_workflows_drops_are_its_own_entry_and_a_secret_does_not_fail_the_bundle), new SecretPolicy(MayBind: false));
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["masked"] = Export("Masked", HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "***", ["X-Plain"] = "yes" })),
            ["foreign"] = Export("Foreign", HttpDefinition(new Dictionary<string, string> { ["X-Token"] = "enc:minted-for-another-workflow" })),
            ["reference"] = Export("Reference", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference })),
            ["clean"] = Export("Clean", HttpDefinition(new Dictionary<string, string> { ["X-Plain"] = "yes" })),
        };
        var (zip, request) = Bundle(workflows, [Item("masked"), Item("foreign"), Item("reference"), Item("clean")]);

        var result = await rig.Bundles.ImportBundleAsync(rig.UserId, zip, request);

        result.Workflows.Should().HaveCount(4).And.OnlyContain(w => w.VersionPublished, "no drop stops a workflow publishing");
        var byName = result.Workflows.ToDictionary(w => w.WorkflowName!);
        byName["Masked"].DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "masked")]);
        byName["Foreign"].DroppedSecrets.Should().BeEquivalentTo([Site("X-Token", "foreign-protected")]);
        byName["Reference"].DroppedSecrets.Should().BeEquivalentTo([Site("X-Ref", "reference-refused: " + TestCodec.RefusedBind)]);
        byName["Clean"].DroppedSecrets.Should().BeEmpty();
        (await rig.StoredHeadersAsync(byName["Masked"].WorkflowId)).Should().Equal(new Dictionary<string, string> { ["X-Plain"] = "yes" });
        (await rig.StoredHeadersAsync(byName["Reference"].WorkflowId)).Should().BeEmpty("the refused reference was the only entry");
    }

    [Fact]
    public async Task Pointing_the_calls_of_a_copy_keeps_the_entries_the_import_stored_and_the_folder_key()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(Pointing_the_calls_of_a_copy_keeps_the_entries_the_import_stored_and_the_folder_key));
        var folder = new Reeve.Domain.Entities.AutomationFolder(Guid.NewGuid(), "Bundles", null, null, rig.UserId, Now);
        rig.Db.AutomationFolders.Add(folder);
        await rig.Db.SaveChangesAsync();
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = Export("Mutual A", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference, ["Authorization"] = "***" }, callee: sourceB.ToString())),
            ["b"] = Export("Mutual B", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference, ["X-Token"] = "plain-token" }, callee: sourceA.ToString())),
        };
        var (zip, request) = Bundle(workflows, [Item("a", sourceA), Item("b", sourceB)], folder.Id);

        var result = await rig.Bundles.ImportBundleAsync(rig.UserId, zip, request);

        var byName = result.Workflows.ToDictionary(w => w.WorkflowName!);
        byName["Mutual A"].DroppedSecrets.Should().BeEquivalentTo([Site("Authorization", "masked")]);
        byName["Mutual B"].DroppedSecrets.Should().BeEmpty();
        var headersA = await rig.StoredHeadersAsync(byName["Mutual A"].WorkflowId);
        var headersB = await rig.StoredHeadersAsync(byName["Mutual B"].WorkflowId);
        headersA.Should().Equal(new Dictionary<string, string> { ["X-Ref"] = Reference });
        headersB!.Keys.Should().BeEquivalentTo(["X-Ref", "X-Token"]);
        headersB["X-Ref"].Should().Be(Reference);
        headersB["X-Token"].Should().StartWith("enc:" + byName["Mutual B"].WorkflowId.ToString("N"), "the pointing update keeps the protected entry the import stored, not the stars it was shown");
        foreach (var name in new[] { "Mutual A", "Mutual B" })
        {
            rig.Db.ClearBoth();
            var workflow = await rig.Db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == byName[name].WorkflowId);
            workflow.HostMetadata.Should().Equal(new Dictionary<string, string> { ["folderId"] = folder.Id.ToString("D") });
        }
    }

    [Fact]
    public async Task Pointing_the_calls_protects_nothing_again_and_binds_each_reference_once()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(Pointing_the_calls_protects_nothing_again_and_binds_each_reference_once));
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = Export("Mutual A", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference }, callee: sourceB.ToString())),
            ["b"] = Export("Mutual B", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference, ["X-Token"] = "plain-token" }, callee: sourceA.ToString())),
        };
        var (zip, request) = Bundle(workflows, [Item("a", sourceA), Item("b", sourceB)]);

        var result = await rig.Bundles.ImportBundleAsync(rig.UserId, zip, request);

        var b = result.Workflows.Single(w => w.WorkflowName == "Mutual B").WorkflowId;
        rig.Codec.Minted.Should().ContainSingle();
        (await rig.StoredHeadersAsync(b))!["X-Token"].Should().Be(rig.Codec.Minted.Single());
        rig.SecretRows().Should().Equal(("secrets.bind", Reference), ("secrets.bind", Reference));
    }

    [Fact]
    public async Task A_reference_refused_in_the_first_pass_is_not_asked_for_again_when_the_calls_are_pointed()
    {
        using var rig = await ImportSecretsRig.CreateAsync(
            nameof(A_reference_refused_in_the_first_pass_is_not_asked_for_again_when_the_calls_are_pointed), new SecretPolicy(MayBind: false));
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = Export("Mutual A", HttpDefinition(new Dictionary<string, string> { ["X-Plain"] = "yes" }, callee: sourceB.ToString())),
            ["b"] = Export("Mutual B", HttpDefinition(new Dictionary<string, string> { ["X-Ref"] = Reference }, callee: sourceA.ToString())),
        };
        var (zip, request) = Bundle(workflows, [Item("a", sourceA), Item("b", sourceB)]);

        var result = await rig.Bundles.ImportBundleAsync(rig.UserId, zip, request);

        result.Workflows.SelectMany(w => w.Diagnostics).Should().NotContain(d => d.RuleId == "bundle-calls-not-pointed");
        result.Workflows.Single(w => w.WorkflowName == "Mutual B").DroppedSecrets.Should().ContainSingle();
    }

    [Fact]
    public async Task A_block_name_survives_a_bundle_whose_calls_are_pointed_at_the_copies_and_its_export()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_block_name_survives_a_bundle_whose_calls_are_pointed_at_the_copies_and_its_export));
        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = Export("Mutual A", Named(HttpDefinition(null, callee: sourceB.ToString()), "call", "Hand over")),
            ["b"] = Export("Mutual B", Named(HttpDefinition(null, callee: sourceA.ToString()), "call", "Hand back")),
        };
        var (zip, request) = Bundle(workflows, [Item("a", sourceA), Item("b", sourceB)]);

        var result = await rig.Bundles.ImportBundleAsync(rig.UserId, zip, request);
        var a = result.Workflows.Single(w => w.WorkflowName == "Mutual A").WorkflowId;
        var b = result.Workflows.Single(w => w.WorkflowName == "Mutual B").WorkflowId;
        var exportedZip = await rig.Bundles.ExportBundleAsync(rig.UserId, [a, b], []);

        NameOf((await rig.Workflows.GetWorkflowAsync(rig.UserId, a)).DefinitionJson, "call").Should().Be("Hand over");
        NameOf((await rig.Workflows.GetWorkflowAsync(rig.UserId, b)).DefinitionJson, "call").Should().Be("Hand back");
        using var archive = new ZipArchive(new MemoryStream(exportedZip));
        var names = archive.Entries.Where(e => e.FullName.StartsWith("workflows/", StringComparison.Ordinal)).Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            var exported = JsonSerializer.Deserialize<WorkflowExportDto>(reader.ReadToEnd(), Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire)!;
            return NameOf(exported.DefinitionJson, "call");
        });
        names.Should().BeEquivalentTo(["Hand over", "Hand back"]);
    }

    [Fact]
    public async Task A_bundle_export_shows_stars_for_a_protected_entry_and_the_reference_as_written()
    {
        using var rig = await ImportSecretsRig.CreateAsync(nameof(A_bundle_export_shows_stars_for_a_protected_entry_and_the_reference_as_written));
        var created = await rig.Workflows.CreateWorkflowAsync(rig.UserId, new CreateWorkflowRequest(
            "Source", null, HttpDefinition(new Dictionary<string, string> { ["Authorization"] = "Bearer source-token", ["X-Ref"] = Reference }), null, null));

        var zip = await rig.Bundles.ExportBundleAsync(rig.UserId, [created.Workflow.Id], []);

        using var archive = new ZipArchive(new MemoryStream(zip));
        using var reader = new StreamReader(archive.Entries.Single(e => e.FullName.StartsWith("workflows/", StringComparison.Ordinal)).Open());
        var exported = JsonSerializer.Deserialize<WorkflowExportDto>(reader.ReadToEnd(), Reeve.Contracts.Serialization.JsonSerializerOptionsDefaults.CanonicalWire)!;
        HeadersOf(exported.DefinitionJson).Should().Equal(new Dictionary<string, string> { ["Authorization"] = "***", ["X-Ref"] = Reference });
    }
}
