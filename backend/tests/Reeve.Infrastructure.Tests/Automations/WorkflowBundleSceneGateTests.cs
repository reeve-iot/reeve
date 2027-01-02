using System.IO.Compression;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using ISceneService = Reeve.Application.Scenes.ISceneService;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using Xunit;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBundleSceneGateTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).UseDistinctTransactions().Options);
    private readonly ISceneService scenes = Substitute.For<ISceneService>();
    private readonly Reeve.Application.Devices.ModelFindings.IObjectFindings findings = Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>();
    private readonly WorkflowBundleService sut;

    public WorkflowBundleSceneGateTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new WorkflowBundleService(db, db.WorkflowStore(), clock, Substitute.For<IWorkflowService>(), draftPublisher: new WorkflowDraftPublisher(null!, null!, null!, null!),
            findings: findings,
            secrets: new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(new WorkflowBlockRegistry([], [], true), null), DeploymentCapabilities.All, scenes, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), WorkflowContextForTests.NamesFor(db));
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_bundle_scene_the_importer_may_not_create_refuses_the_import_before_anything_is_written()
    {
        var exported = Guid.NewGuid();
        var mapped = Guid.NewGuid();
        var importer = Guid.NewGuid();
        scenes.EnsureCanCreateSceneAsync(importer, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("scenes.manage")));

        var act = () => sut.ImportBundleAsync(importer, ManifestOnlyBundle(), Request(exported, mapped));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        (await db.Scenes.AnyAsync()).Should().BeFalse();
        await scenes.Received(1).EnsureCanCreateSceneAsync(
            importer, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { mapped })), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_bundle_of_scenes_is_stored_with_mapped_devices_and_the_chosen_names_and_their_findings_are_settled_together()
    {
        var exported = Guid.NewGuid();
        var mapped = Guid.NewGuid();
        var importer = Guid.NewGuid();
        var request = Request(exported, mapped) with { SceneNameOverrides = new Dictionary<string, string> { ["night"] = "Bedtime" } };

        var result = await sut.ImportBundleAsync(importer, ManifestOnlyBundle(), request);

        result.WorkflowIds.Should().BeEmpty();
        var sceneId = result.SceneIds.Should().ContainSingle().Subject;
        var stored = await db.Scenes.Include(scene => scene.DeviceActions).SingleAsync(scene => scene.Id == sceneId);
        stored.Name.Should().Be("Bedtime");
        stored.CreatedByUserId.Should().Be(importer);
        stored.DeviceActions.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(mapped);
        await findings.Received(1).SettleAsync(
            Arg.Is<IReadOnlyCollection<Reeve.Application.Devices.ModelFindings.FindingObject>>(objects => objects.Single().ObjectId == sceneId),
            Arg.Any<IReadOnlyCollection<Reeve.Application.Devices.ModelFindings.DeviceReference>>(), Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_scene_without_a_chosen_name_keeps_the_exported_one()
    {
        var exported = Guid.NewGuid();

        var result = await sut.ImportBundleAsync(Guid.NewGuid(), ManifestOnlyBundle(), Request(exported, exported));

        (await db.Scenes.SingleAsync(scene => scene.Id == result.SceneIds.Single())).Name.Should().Be("Night");
    }

    private static BundleImportRequest Request(Guid exportedDevice, Guid mappedDevice) => new(
        new BundleManifest("1.0", "Bundle", null, null, null, Now, [], [], [new BundleManifestItem("night", "Night", null)]),
        new Dictionary<string, WorkflowExportDto>(),
        new Dictionary<string, SceneExportDto>
        {
            ["night"] = new("1.0", Now, "Night", null, null, null, true,
                [new SceneExportDeviceActionDto(exportedDevice, "light.isOn", "{\"isOn\":true}")]),
        },
        new Dictionary<string, string> { [exportedDevice.ToString()] = mappedDevice.ToString() },
        null, null, null, null);

    private static byte[] ManifestOnlyBundle()
    {
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Bundle",
            createdAtUtc = Now,
            requiredPluginIds = Array.Empty<string>(),
            workflows = Array.Empty<object>(),
            scenes = Array.Empty<object>(),
        };
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("manifest.json").Open();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            entry.Write(bytes, 0, bytes.Length);
        }

        return stream.ToArray();
    }
}
