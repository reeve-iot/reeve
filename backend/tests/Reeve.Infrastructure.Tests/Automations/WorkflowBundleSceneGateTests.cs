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
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly ISceneService scenes = Substitute.For<ISceneService>();
    private readonly WorkflowBundleService sut;

    public WorkflowBundleSceneGateTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new WorkflowBundleService(db, db.WorkflowStore(), clock, Substitute.For<IWorkflowService>(), draftPublisher: null!,
            modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            secrets: new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(new WorkflowBlockRegistry([], []), null),
            Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All, scenes);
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
