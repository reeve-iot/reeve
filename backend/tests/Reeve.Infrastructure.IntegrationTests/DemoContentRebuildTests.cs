using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DemoContentRebuildTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task A_demo_scene_with_a_removed_device_is_rebuilt_in_place_and_the_rest_is_left_alone()
    {
        using var db = TestDbContextFactory.Create(nameof(A_demo_scene_with_a_removed_device_is_rebuilt_in_place_and_the_rest_is_left_alone), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(db);
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(db);
        var builder = DemoContentBuilderTests.CreateBuilder(db);
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        var broken = await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Name == "Movie Night");
        var whole = await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Name == "Good Morning");
        var removed = Guid.NewGuid();
        await db.SceneDeviceActions.Where(a => a.Id == broken.DeviceActions.First().Id).ExecuteUpdateAsync(set => set.SetProperty(a => a.LogicalDeviceId, removed));
        var userScene = new Scene(Guid.NewGuid(), "My evening", null, null, null, true, target.OwnerUserId, Now);
        userScene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), userScene.Id, removed, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(userScene);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);
        db.ChangeTracker.Clear();

        var rebuilt = await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Name == "Movie Night");
        rebuilt.Id.Should().Be(broken.Id, "automations and dashboards point at the scene's id");
        rebuilt.DeviceActions.Should().NotBeEmpty().And.OnlyContain(a => inventory.Values.Contains(a.LogicalDeviceId));
        rebuilt.OrderedDeviceActions.Select(a => a.Position).Should().Equal(Enumerable.Range(0, rebuilt.DeviceActions.Count), "a rebuilt scene orders its actions from the start");
        (await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Name == "Good Morning"))
            .DeviceActions.Select(a => a.Id).Should().BeEquivalentTo(whole.DeviceActions.Select(a => a.Id), "a working demo scene is not rewritten");
        (await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Id == userScene.Id))
            .DeviceActions.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(removed, "a user's scene is never touched, broken or not");
    }

    [Fact]
    public async Task A_demo_dashboard_with_a_removed_device_is_rebuilt_and_a_user_dashboard_is_not()
    {
        using var db = TestDbContextFactory.Create(nameof(A_demo_dashboard_with_a_removed_device_is_rebuilt_and_a_user_dashboard_is_not), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(db);
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(db);
        var builder = DemoContentBuilderTests.CreateBuilder(db);
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        var removed = Guid.NewGuid();
        var brokenDefinition = $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"device","deviceId":"{{{removed}}}"}]}}""";
        var security = await db.SharedDashboards.SingleAsync(d => d.Id == DemoContentIds.SecurityDashboard);
        security.Update(security.Name, brokenDefinition, Now);
        var climate = await db.SharedDashboards.SingleAsync(d => d.Id == DemoContentIds.ClimateEnergyDashboard);
        var editedClimate = climate.DefinitionJson.Replace("\"rootContainer\"", "\"edited\":true,\"rootContainer\"");
        editedClimate.Should().NotBe(climate.DefinitionJson);
        climate.Update(climate.Name, editedClimate, Now);
        var userDashboard = new SharedDashboard(Guid.NewGuid(), "Mine", brokenDefinition, false, Now);
        db.SharedDashboards.Add(userDashboard);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);
        db.ChangeTracker.Clear();

        (await db.SharedDashboards.AsNoTracking().SingleAsync(d => d.Id == DemoContentIds.SecurityDashboard)).DefinitionJson
            .Should().NotContain(removed.ToString(), "the broken demo dashboard is rebuilt from its builder").And.Contain("rootContainer");
        SameJson((await db.SharedDashboards.AsNoTracking().SingleAsync(d => d.Id == DemoContentIds.ClimateEnergyDashboard)).DefinitionJson,
            editedClimate).Should().BeTrue("a working demo dashboard keeps the user's edits");
        SameJson((await db.SharedDashboards.AsNoTracking().SingleAsync(d => d.Id == userDashboard.Id)).DefinitionJson,
            brokenDefinition).Should().BeTrue("a user's dashboard is never rewritten");
    }

    private static bool SameJson(string actual, string expected) => JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected));

    [Fact]
    public async Task A_broken_demo_automation_is_rebound_through_the_automation_service_and_a_working_one_is_not()
    {
        using var db = TestDbContextFactory.Create(nameof(A_broken_demo_automation_is_rebound_through_the_automation_service_and_a_working_one_is_not), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(db);
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(db);
        var service = Substitute.For<IAutomationService>();
        var builder = DemoContentBuilderTests.CreateBuilder(db, automations: service);
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        var automations = await db.Automations.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
        automations.Should().HaveCountGreaterThan(1).And.OnlyContain(a => a.Id == DemoContentIds.Automation(a.Name));
        var broken = automations[0];
        var removed = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), broken.Id, "DeviceEvent",
            $$"""{"deviceId":"{{removed}}","eventType":"button.singleClick"}""", true, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        await service.Received(1).UpdateAutomationAsync(broken.CreatedByUserId, broken.Id,
            Arg.Is<UpdateAutomationRequest>(request => request.Name == broken.Name && request.WorkflowId == broken.WorkflowId
                && request.Triggers != null && request.Triggers.All(t => t.Id == null && !t.ConfigurationJson.Contains(removed.ToString()))),
            Arg.Any<CancellationToken>());
        await service.ReceivedWithAnyArgs(1).UpdateAutomationAsync(default, default, default!, default);
        (await db.Automations.AsNoTracking().Select(a => a.Id).ToListAsync()).Should().BeEquivalentTo(automations.Select(a => a.Id),
            "a reseed neither deletes nor re-creates a demo automation");
    }

    [Fact]
    public async Task User_objects_under_demo_names_survive_a_reseed_unchanged_even_when_broken()
    {
        using var db = TestDbContextFactory.Create(nameof(User_objects_under_demo_names_survive_a_reseed_unchanged_even_when_broken), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(db);
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(db);
        var service = Substitute.For<IAutomationService>();
        var builder = DemoContentBuilderTests.CreateBuilder(db, automations: service);
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);

        var removed = Guid.NewGuid();
        var demoScene = await db.Scenes.SingleAsync(s => s.Name == "Good Night");
        var demoAutomation = await db.Automations.SingleAsync(a => a.Name == "Doorbell");
        db.Scenes.Remove(demoScene);
        db.Automations.Remove(demoAutomation);
        await db.SaveChangesAsync();
        var userScene = new Scene(Guid.NewGuid(), "Good Night", null, null, null, true, target.OwnerUserId, Now);
        userScene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), userScene.Id, removed, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        var userAutomation = new Automation(Guid.NewGuid(), "doorbell", "mine", demoAutomation.WorkflowId, demoAutomation.InputParametersJson, true, false,
            demoAutomation.CreatedByUserId, Now);
        db.Scenes.Add(userScene);
        db.Automations.Add(userAutomation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), userAutomation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{removed}}","eventType":"button.singleClick"}""", true, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);
        db.ChangeTracker.Clear();

        (await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Name == "Good Night"))
            .Should().Match<Scene>(s => s.Id == userScene.Id && s.DeviceActions.Count == 1 && s.DeviceActions.First().LogicalDeviceId == removed);
        var automation = await db.Automations.AsNoTracking().Include(a => a.Triggers).SingleAsync(a => a.Name.ToLower() == "doorbell");
        automation.Id.Should().Be(userAutomation.Id);
        automation.Triggers.Should().ContainSingle().Which.ConfigurationJson.Should().Contain(removed.ToString());
        await service.DidNotReceiveWithAnyArgs().UpdateAutomationAsync(default, default, default!, default);
    }
}
