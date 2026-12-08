using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneModelRevalidationWiringTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly IDeviceModelRevalidator revalidator = Substitute.For<IDeviceModelRevalidator>();
    private readonly Guid userId = Guid.NewGuid();
    private readonly SceneService sut;

    public SceneModelRevalidationWiringTests() => sut = new SceneService(
        db, Substitute.For<ISystemClock>(), Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
        modelRevalidator: revalidator, modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task Creating_and_updating_a_scene_revalidates_its_references()
    {
        var created = await sut.CreateSceneAsync(userId, new CreateSceneRequest(
            "Scene", null, null, null, true, []));
        await revalidator.Received(1).RevalidateObjectAsync("scene", created.Id, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());

        await sut.UpdateSceneAsync(userId, created.Id, new UpdateSceneRequest(
            "Renamed", null, null, null, true, [], BypassExecutorPermissions: false));
        await revalidator.Received(2).RevalidateObjectAsync("scene", created.Id, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_a_scene_clears_its_model_findings()
    {
        var created = await sut.CreateSceneAsync(userId, new CreateSceneRequest(
            "Scene", null, null, null, true, []));

        await sut.DeleteSceneAsync(userId, created.Id);

        await revalidator.Received(2).RevalidateObjectAsync("scene", created.Id, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Updating_and_deleting_a_scene_scan_the_devices_it_referenced_before_the_write()
    {
        var created = await sut.CreateSceneAsync(userId, new CreateSceneRequest("Scene", null, null, null, true, []));
        var deviceId = Guid.NewGuid();
        revalidator.ReadReferencedDeviceIdsAsync("scene", created.Id, Arg.Any<CancellationToken>()).Returns(new[] { deviceId });

        await sut.UpdateSceneAsync(userId, created.Id, new UpdateSceneRequest("Renamed", null, null, null, true, [], BypassExecutorPermissions: false));
        await sut.DeleteSceneAsync(userId, created.Id);

        await revalidator.Received(2).RevalidateObjectAsync("scene", created.Id,
            Arg.Is<IReadOnlyCollection<Guid>>(devices => devices.SequenceEqual(new[] { deviceId })), Arg.Any<CancellationToken>());
    }
}
