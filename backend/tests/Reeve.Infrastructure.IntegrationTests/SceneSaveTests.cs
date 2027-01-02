using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneSaveTests
{
    private static readonly DateTimeOffset Created = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Created.AddHours(1);
    private const string On = """{"kind":0,"boolValue":true}""";

    private static SceneService Service(ReeveDbContext db, DateTimeOffset now, IAuditWriter audit) =>
        new(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new TestClock(now), Substitute.For<IDeviceService>(), audit,
            findings: new ObjectFindings(db, Substitute.For<IBusinessEvents>()),
            modelFindingQuery: Substitute.For<IDeviceModelFindingQuery>(),
            scopeFactory: Substitute.For<IServiceScopeFactory>());

    private static string Brightness(int value) => $$"""{"kind":2,"numberValue":{{value}}}""";

    [Fact]
    public async Task An_unchanged_save_writes_and_audits_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(An_unchanged_save_writes_and_audits_nothing)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var created = await Service(db, Created, Substitute.For<IAuditWriter>()).CreateSceneAsync(userId,
            new CreateSceneRequest("Evening", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", On)]));
        db.ChangeTracker.Clear();
        var audit = Substitute.For<IAuditWriter>();

        var saved = await Service(db, Later, audit).UpdateSceneAsync(userId, created.Id,
            new UpdateSceneRequest("Evening", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", On)], false));

        saved.Actions.Select(action => action.Id).Should().Equal(created.Actions.Select(action => action.Id));
        db.ChangeTracker.Clear();
        (await db.Scenes.AsNoTracking().SingleAsync(scene => scene.Id == created.Id)).UpdatedAtUtc.Should().Be(Created);
        audit.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_action_list_keeps_the_unchanged_actions_and_settles_the_findings_until_the_scene_is_deleted()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"scene-findings-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var service = Service(db, Created, Substitute.For<IAuditWriter>());
        var created = await service.CreateSceneAsync(userId,
            new CreateSceneRequest("Evening", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", On)]));
        (await OpenFindingsAsync(db)).Should().Be(0);

        var broken = await service.UpdateSceneAsync(userId, created.Id, new UpdateSceneRequest("Evening", null, null, null, true,
            [new CreateSceneDeviceActionRequest(device, "light.isOn", On), new CreateSceneDeviceActionRequest(device, "light.brightness", Brightness(30))],
            false));

        broken.Actions.First().Id.Should().Be(created.Actions.Single().Id);
        (await OpenFindingsAsync(db)).Should().Be(1);

        await service.DeleteSceneAsync(userId, created.Id);

        (await OpenFindingsAsync(db)).Should().Be(0);
    }

    private static Task<int> OpenFindingsAsync(ReeveDbContext db) =>
        db.DeviceModelFindings.AsNoTracking().CountAsync(finding => finding.ClearedAtUtc == null);
}
