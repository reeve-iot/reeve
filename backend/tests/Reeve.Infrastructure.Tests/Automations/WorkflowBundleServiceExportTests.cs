using System.IO.Compression;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Core.Model;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBundleServiceExportTests : IDisposable
{
    private readonly ReeveDbContext _db;
    private readonly WorkflowBundleService _sut;
    private readonly DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Guid _userId = Guid.NewGuid();

    public WorkflowBundleServiceExportTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        _db = new ReeveDbContext(options);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_now);

        var workflowService = Substitute.For<IWorkflowService>();

        _sut = new WorkflowBundleService(_db, _db.WorkflowStore(), clock, workflowService, draftPublisher: null!,
            modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            secrets: new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true), null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Scenes.ISceneService>());
    }

    public void Dispose() => _db.Dispose();

    private async Task<Workflow> SeedWorkflowWithConcurrencyAsync(
        string name,
        WorkflowMode mode,
        int maxConcurrentRuns,
        int maxQueuedRuns,
        WorkflowOverflowBehavior overflowBehavior,
        string? checkpointPolicyJson = null)
    {
        if (!_db.Users.Any(u => u.Id == _userId))
        {
            _db.Users.Add(new User(_userId, $"user_{_userId:N}", "Test", null, UserStatus.Active, false));
            await _db.SaveChangesAsync();
        }

        var wf = SeededWorkflow.New(Guid.NewGuid(), name, "desc", "{\"nodes\":[]}", null, null, true, _userId, _now, null);
        wf.ConfigureConcurrency(mode, maxConcurrentRuns, maxQueuedRuns, overflowBehavior, _now);
        wf.SetCheckpointPolicyJson(checkpointPolicyJson, _now);

        var ver = new WorkflowVersion(Guid.NewGuid(), wf.Id, 1, "{\"nodes\":[]}",
            null, null, _userId, _now, isPublished: true, publishedAtUtc: _now);

        _db.WorkflowStore().Workflows.Add(wf);
        await _db.SaveBothAsync();
        wf.SetCurrentVersion(ver, _now);
        _db.WorkflowStore().WorkflowVersions.Add(ver);
        await _db.SaveBothAsync();
        return wf;
    }

    private static string ReadWorkflowEntry(byte[] bundle, out JsonElement root)
    {
        using var ms = new MemoryStream(bundle);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.Entries.Single(e => e.FullName.StartsWith("workflows/", StringComparison.Ordinal));
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        root = JsonElement.Parse(json);
        return json;
    }

    [Fact]
    public async Task Export_writes_the_four_concurrency_fields()
    {
        var wf = await SeedWorkflowWithConcurrencyAsync(
            "Concurrent WF",
            WorkflowMode.Queued,
            maxConcurrentRuns: 3,
            maxQueuedRuns: 7,
            WorkflowOverflowBehavior.Error);

        var bundle = await _sut.ExportBundleAsync(_userId, [wf.Id], []);

        ReadWorkflowEntry(bundle, out var root);

        root.TryGetProperty("mode", out var modeEl).Should().BeTrue("the export must carry the concurrency mode");
        modeEl.GetString().Should().Be("Queued");

        root.TryGetProperty("maxConcurrentRuns", out var maxConcEl).Should().BeTrue();
        maxConcEl.GetInt32().Should().Be(3);

        root.TryGetProperty("maxQueuedRuns", out var maxQueuedEl).Should().BeTrue();
        maxQueuedEl.GetInt32().Should().Be(7);

        root.TryGetProperty("overflowBehavior", out var overflowEl).Should().BeTrue();
        overflowEl.GetString().Should().Be("Error");
    }

    [Fact]
    public async Task Export_serialises_on_the_canonical_wire_path_camelCase()
    {
        var wf = await SeedWorkflowWithConcurrencyAsync(
            "Canonical WF",
            WorkflowMode.Single,
            maxConcurrentRuns: 1,
            maxQueuedRuns: 10,
            WorkflowOverflowBehavior.Drop);

        var bundle = await _sut.ExportBundleAsync(_userId, [wf.Id], []);

        var json = ReadWorkflowEntry(bundle, out var root);

        json.Should().Contain("\"schemaVersion\"");
        json.Should().Contain("\"definitionJson\"");
        json.Should().NotContain("\"SchemaVersion\"");
        json.Should().NotContain("\"DefinitionJson\"");

        root.TryGetProperty("name", out _).Should().BeTrue();
        root.TryGetProperty("mode", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Export_default_concurrency_round_trips_single_drop()
    {
        var wf = await SeedWorkflowWithConcurrencyAsync(
            "Default WF",
            WorkflowMode.Single,
            maxConcurrentRuns: 1,
            maxQueuedRuns: 10,
            WorkflowOverflowBehavior.Drop);

        var bundle = await _sut.ExportBundleAsync(_userId, [wf.Id], []);
        ReadWorkflowEntry(bundle, out var root);

        root.GetProperty("mode").GetString().Should().Be("Single");
        root.GetProperty("maxConcurrentRuns").GetInt32().Should().Be(1);
        root.GetProperty("maxQueuedRuns").GetInt32().Should().Be(10);
        root.GetProperty("overflowBehavior").GetString().Should().Be("Drop");
    }

    [Fact]
    public async Task Bundle_export_and_import_conversion_preserve_checkpoint_policy()
    {
        const string checkpointPolicy = "{\"Mode\":\"EveryBlock\"}";
        var wf = await SeedWorkflowWithConcurrencyAsync(
            "Checkpoint policy workflow", WorkflowMode.Single, 1, 10, WorkflowOverflowBehavior.Drop, checkpointPolicy);

        var bundle = await _sut.ExportBundleAsync(_userId, [wf.Id], []);
        ReadWorkflowEntry(bundle, out var root);
        root.GetProperty("checkpointPolicyJson").GetString().Should().Be(checkpointPolicy);

        var converted = await WorkflowBundleService.ConvertFormRequestToBundleImportAsync(bundle,
            new BundleImportFormRequest(null, null, null, null, null));
        converted.Workflows.Values.Should().ContainSingle()
            .Which.CheckpointPolicyJson.Should().Be(checkpointPolicy);
    }
}
