using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Blueprints;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowExportFilesTests
{
    private const string Removed = "checkpointPolicyJson";

    public static TheoryData<string> RemovedMemberValues() => new()
    {
        "null",
        "\"{\\\"Mode\\\":\\\"EveryBlock\\\"}\"",
        "{\"Mode\":\"EveryBlock\"}",
    };

    private static JsonObject Export() => new()
    {
        ["schemaVersion"] = "1.0",
        ["exportedAtUtc"] = "2026-05-01T00:00:00+00:00",
        ["name"] = "Older export",
        ["definitionJson"] = "{}",
    };

    private static string Export(string member, string value)
    {
        var export = Export();
        export[member] = JsonNode.Parse(value);
        return export.ToJsonString();
    }

    private static byte[] Bundle(string workflowJson)
    {
        var manifest = new BundleManifest(
            "1.0", "Bundle", null, null, null, DateTimeOffset.UnixEpoch, [], [new BundleManifestItem("wf", "WF", null)], []);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "manifest.json", JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
            Write(zip, "workflows/wf.json", workflowJson);
        }

        return buffer.ToArray();
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var entry = zip.CreateEntry(name).Open();
        entry.Write(Encoding.UTF8.GetBytes(content));
    }

    private static Task<BundleImportRequest> Import(string workflowJson) =>
        WorkflowBundleService.ConvertFormRequestToBundleImportAsync(
            Bundle(workflowJson), new BundleImportFormRequest(null, null, null, null, null));

    [Theory]
    [MemberData(nameof(RemovedMemberValues))]
    public async Task A_bundle_whose_workflow_still_has_a_checkpoint_policy_is_read(string value)
    {
        var request = await Import(Export(Removed, value));

        request.Workflows.Values.Should().ContainSingle().Which.Name.Should().Be("Older export");
    }

    [Fact]
    public async Task A_bundle_whose_workflow_has_another_unknown_member_is_refused()
    {
        var read = () => Import(Export("isEnabled", "true"));

        (await read.Should().ThrowAsync<InvalidOperationException>())
            .Which.InnerException.Should().BeOfType<JsonException>().Which.Message.Should().Contain("isEnabled");
    }

    [Theory]
    [MemberData(nameof(RemovedMemberValues))]
    public void A_blueprint_whose_content_still_has_a_checkpoint_policy_is_read(string value)
    {
        var export = BlueprintContentExport.Read(Export(Removed, value), "toggle");

        export!.Name.Should().Be("Older export");
    }

    [Fact]
    public void A_new_export_does_not_write_the_checkpoint_policy()
    {
        var export = new WorkflowExportDto("1.0", DateTimeOffset.UnixEpoch, "New", null, "{}", null, null);

        var written = JsonSerializer.Serialize(export, WorkflowExportFiles.Wire);

        JsonNode.Parse(written)!.AsObject().Select(member => member.Key).Should().Contain("definitionJson").And.NotContain(Removed);
    }
}
