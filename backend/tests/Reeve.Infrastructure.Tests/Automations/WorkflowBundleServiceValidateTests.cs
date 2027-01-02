using System.IO.Compression;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions.Automations;
using Reeve.Infrastructure.Persistence;
using Xunit;

using ReeveWorkflow.Abstractions;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;
namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBundleServiceValidateTests : IDisposable
{
    private readonly ReeveDbContext _db;
    private readonly IWorkflowService _workflowService;
    private readonly WorkflowBundleService _sut;

    public WorkflowBundleServiceValidateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _db = new ReeveDbContext(options);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        _workflowService = Substitute.For<IWorkflowService>();
        _workflowService
            .ValidateWorkflowImportAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowImportValidationResult([], [], [], []));

        _sut = new WorkflowBundleService(_db, _db.WorkflowStore(), clock, _workflowService, draftPublisher: null!,
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            secrets: new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true), null), DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Scenes.ISceneService>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), WorkflowContextForTests.NamesFor(_db));
    }

    public void Dispose() => _db.Dispose();

    private static byte[] BuildBundle(string workflowSlug, string workflowJson)
    {
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Test Bundle",
            description = (string?)null,
            author = (string?)null,
            license = (string?)null,
            createdAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            requiredPluginIds = Array.Empty<string>(),
            workflows = new[] { new { slug = workflowSlug, name = "WF", description = (string?)null } },
            scenes = Array.Empty<object>()
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var manifestEntry = zip.CreateEntry("manifest.json");
            using (var s = manifestEntry.Open())
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
                s.Write(bytes, 0, bytes.Length);
            }

            var wfEntry = zip.CreateEntry($"workflows/{workflowSlug}.json");
            using (var s = wfEntry.Open())
            {
                var bytes = Encoding.UTF8.GetBytes(workflowJson);
                s.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    private static string DefinitionOf(string nodeId) =>
        "{\"nodes\":[{\"id\":\"" + nodeId + "\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},"
        + "\"configuration\":{}}],\"edges\":[]}";

    private static readonly string CallerDefinition = DefinitionOf("caller");

    private static readonly string CalleeDefinition = DefinitionOf("callee");

    private static byte[] BuildTwoWorkflowBundle(Guid calleeSourceId)
    {
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Test Bundle",
            createdAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            requiredPluginIds = Array.Empty<string>(),
            workflows = new object[]
            {
                new { slug = "caller", name = "Caller" },
                new { slug = "callee", name = "Callee", sourceId = calleeSourceId },
            },
            scenes = Array.Empty<object>()
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, document) in new (string, object)[]
            {
                ("manifest.json", manifest),
                ("workflows/caller.json", new { schemaVersion = "1.0", name = "Caller", definitionJson = CallerDefinition }),
                ("workflows/callee.json", new { schemaVersion = "1.0", name = "Callee", definitionJson = CalleeDefinition }),
            })
            {
                using var entry = zip.CreateEntry(path).Open();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
                entry.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    private const int Megabyte = 1024 * 1024;

    public static TheoryData<string, string> OversizedBundles()
    {
        var data = new TheoryData<string, string>();
        foreach (var door in new[] { "validate", "import" })
        {
            foreach (var bundle in new[] { "archive over 5 MB", "over 50 files", "entry inflating over 5 MB", "entries inflating over 20 MB", "a manifest naming a file twice" })
                data.Add(door, bundle);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OversizedBundles))]
    public async Task A_bundle_over_a_size_or_count_limit_is_refused_by_both_doors(string door, string bundle)
    {
        var data = bundle switch
        {
            "archive over 5 MB" => BuildPaddedBundle(CompressionLevel.NoCompression, 5 * Megabyte + 1),
            "over 50 files" => BuildPaddedBundle([.. Enumerable.Repeat(1, 51)]),
            "entry inflating over 5 MB" => BuildPaddedBundle(5 * Megabyte + 1),
            "entries inflating over 20 MB" => BuildPaddedBundle(4 * Megabyte, 4 * Megabyte, 4 * Megabyte, 4 * Megabyte, 4 * Megabyte, 1),
            _ => BuildPaddedBundle(CompressionLevel.Optimal, ["wf-0", "wf-0"], 1),
        };

        await Through(door, data).Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("import")]
    public async Task An_entry_that_understates_its_size_is_refused_as_a_broken_archive(string door)
    {
        var data = DeclareSizes(BuildPaddedBundle(6 * Megabyte), 6 * Megabyte, 100);

        await Through(door, data).Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("validate", "workflow")]
    [InlineData("import", "workflow")]
    [InlineData("validate", "manifest")]
    [InlineData("import", "manifest")]
    public async Task An_entry_that_is_not_valid_json_is_refused_by_both_doors(string door, string entry)
    {
        var data = entry == "workflow" ? BuildBundle("wf-0", "{\"definitionJson\": ") : MalformedManifestBundle();

        await Through(door, data).Should().ThrowAsync<InvalidOperationException>();
    }

    private static byte[] MalformedManifestBundle()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("manifest.json").Open();
            entry.Write(Encoding.UTF8.GetBytes("{\"workflows\": ["));
        }

        return ms.ToArray();
    }

    private Func<Task> Through(string door, byte[] data) => door == "validate"
        ? () => _sut.ValidateBundleAsync(data)
        : () => WorkflowBundleService.ConvertFormRequestToBundleImportAsync(data, new BundleImportFormRequest(null, null, null, null, null));

    [Theory]
    [InlineData("validate")]
    [InlineData("import")]
    public async Task A_bundle_within_the_limits_is_read_by_both_doors(string door)
    {
        var data = BuildPaddedBundle(4 * Megabyte, 4 * Megabyte, 4 * Megabyte, 4 * Megabyte);

        await Through(door, data).Should().NotThrowAsync();
    }

    private static byte[] BuildPaddedBundle(params int[] workflowBytes) => BuildPaddedBundle(CompressionLevel.Optimal, workflowBytes);

    private static byte[] BuildPaddedBundle(CompressionLevel level, params int[] workflowBytes) =>
        BuildPaddedBundle(level, null, workflowBytes);

    private static byte[] BuildPaddedBundle(CompressionLevel level, string[]? manifestSlugs, params int[] workflowBytes)
    {
        var slugs = workflowBytes.Select((_, i) => $"wf-{i}").ToArray();
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Padded",
            createdAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            requiredPluginIds = Array.Empty<string>(),
            workflows = (manifestSlugs ?? slugs).Select(slug => new { slug, name = slug }).ToArray(),
            scenes = Array.Empty<object>(),
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry("manifest.json").Open())
                entry.Write(JsonSerializer.SerializeToUtf8Bytes(manifest));

            for (var i = 0; i < slugs.Length; i++)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = "1.0", name = slugs[i], definitionJson = DefinitionOf(slugs[i]) });
                using var entry = zip.CreateEntry($"workflows/{slugs[i]}.json", level).Open();
                entry.Write(json);
                if (workflowBytes[i] > json.Length)
                    entry.Write(Encoding.UTF8.GetBytes(new string(' ', workflowBytes[i] - json.Length)));
            }
        }

        return ms.ToArray();
    }

    private static byte[] DeclareSizes(byte[] zip, int actual, int declared)
    {
        var from = BitConverter.GetBytes(actual);
        var to = BitConverter.GetBytes(declared);
        for (var i = 0; i <= zip.Length - 4; i++)
        {
            if (zip.AsSpan(i, 4).SequenceEqual(from))
                to.CopyTo(zip, i);
        }

        return zip;
    }

    [Fact]
    public async Task Validate_bundle_does_not_count_a_workflow_the_bundle_carries_as_missing_but_still_counts_any_other()
    {
        var calleeSourceId = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        _workflowService
            .ValidateWorkflowImportAsync(CallerDefinition, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowImportValidationResult([], [], [], [calleeSourceId.ToString(), elsewhere.ToString()]));

        var result = await _sut.ValidateBundleAsync(BuildTwoWorkflowBundle(calleeSourceId));

        result.WorkflowValidations["caller"].MissingWorkflowIds.Should().Equal(new[] { elsewhere.ToString() },
            "the callee's source id is in the bundle, so its copy exists by the time the caller is imported");
        result.WorkflowValidations["callee"].MissingWorkflowIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Validate_bundle_reads_pascalcase_definition()
    {
        var pascalCaseWorkflowJson = """
        {
          "SchemaVersion": "1.0",
          "ExportedAtUtc": "2026-01-01T00:00:00+00:00",
          "Name": "WF",
          "Description": null,
          "DefinitionJson": "{\"nodes\":[],\"edges\":[]}",
          "InputParametersJson": null,
          "OutputParametersJson": null
        }
        """;

        var bundle = BuildBundle("wf", pascalCaseWorkflowJson);

        var result = await _sut.ValidateBundleAsync(bundle);

        result.Should().NotBeNull();
        result.MissingBlockTypeIds.Should().BeEmpty();

        await _workflowService.Received(1)
            .ValidateWorkflowImportAsync("{\"nodes\":[],\"edges\":[]}", null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Validate_bundle_reads_camelcase_definition()
    {
        var camelCaseWorkflowJson = """
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-01-01T00:00:00+00:00",
          "name": "WF",
          "definitionJson": "{\"nodes\":[],\"edges\":[]}"
        }
        """;

        var bundle = BuildBundle("wf", camelCaseWorkflowJson);

        var result = await _sut.ValidateBundleAsync(bundle);

        result.Should().NotBeNull();
        await _workflowService.Received(1)
            .ValidateWorkflowImportAsync("{\"nodes\":[],\"edges\":[]}", null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Validate_bundle_missing_definition_is_domain_error_not_keynotfound()
    {
        var noDefinitionJson = """
        {
          "schemaVersion": "1.0",
          "name": "WF"
        }
        """;

        var bundle = BuildBundle("wf", noDefinitionJson);

        var act = async () => await _sut.ValidateBundleAsync(bundle);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await act.Should().ThrowAsync<Exception>()).Which
            .Should().NotBeOfType<KeyNotFoundException>();
    }

    private static byte[] BuildBundleWithScenes(string[] declaredScenes, string[] shippedScenes)
    {
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Scenes Bundle",
            createdAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            requiredPluginIds = Array.Empty<string>(),
            workflows = new object[] { new { slug = "caller", name = "Caller" }, new { slug = "callee", name = "Callee" } },
            scenes = declaredScenes.Select(slug => new { slug, name = slug }).ToArray(),
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var documents = new List<(string Path, object Document)>
            {
                ("manifest.json", manifest),
                ("workflows/caller.json", new { schemaVersion = "1.0", name = "Caller", definitionJson = CallerDefinition }),
                ("workflows/callee.json", new { schemaVersion = "1.0", name = "Callee", definitionJson = CalleeDefinition }),
            };
            documents.AddRange(shippedScenes.Select(slug => ($"scenes/{slug}.json", (object)new { name = slug })));
            foreach (var (path, document) in documents)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(JsonSerializer.SerializeToUtf8Bytes(document));
            }
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Validate_bundle_reports_each_missing_block_device_and_room_once_across_its_workflows()
    {
        _workflowService
            .ValidateWorkflowImportAsync(CallerDefinition, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowImportValidationResult(["BlockA", "BlockB"], ["dev-1"], ["room-1"], []));
        _workflowService
            .ValidateWorkflowImportAsync(CalleeDefinition, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowImportValidationResult(["BlockB", "BlockC"], ["dev-1", "dev-2"], ["room-1", "room-2"], []));

        var result = await _sut.ValidateBundleAsync(BuildBundleWithScenes([], []));

        result.MissingBlockTypeIds.Should().BeEquivalentTo("BlockA", "BlockB", "BlockC");
        result.DeviceReferenceIds.Should().BeEquivalentTo("dev-1", "dev-2");
        result.RoomReferenceIds.Should().BeEquivalentTo("room-1", "room-2");
    }

    [Fact]
    public async Task Validate_bundle_names_only_the_scenes_the_manifest_promises_but_the_archive_lacks()
    {
        var result = await _sut.ValidateBundleAsync(BuildBundleWithScenes(["present", "absent"], ["present"]));

        result.MissingSceneIds.Should().Equal("absent");
    }
}
