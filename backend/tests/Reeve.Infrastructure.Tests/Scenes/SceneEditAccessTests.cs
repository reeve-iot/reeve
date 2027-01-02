using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneEditAccessTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly IAuthorizationService access = Substitute.For<IAuthorizationService>();
    private readonly HashSet<Guid> controllable = [];
    private readonly HashSet<Guid> hiddenDevices = [];
    private readonly HashSet<Guid> hiddenScenes = [];
    private readonly ICurrentUserAccessor currentUser = Substitute.For<ICurrentUserAccessor>();
    private HashSet<Guid>? tokenDevices;
    private readonly Guid editor = Guid.NewGuid();
    private readonly Guid lamp;
    private readonly Guid frontDoor;
    private readonly SceneService sut;

    public SceneEditAccessTests()
    {
        lamp = SeedDevice("Lamp");
        frontDoor = SeedDevice("Front door");
        controllable.UnionWith([lamp, frontDoor]);
        access.GetEffectiveDeviceAccessAsync(editor, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => Access(call.ArgAt<Guid>(1), controllable.Contains(call.ArgAt<Guid>(1)), !hiddenDevices.Contains(call.ArgAt<Guid>(1))));
        access.CanAccessSceneAsync(editor, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => !hiddenScenes.Contains(call.ArgAt<Guid>(1)));
        access.GetAccessibleDevicesFilterAsync(editor, Arg.Any<CancellationToken>())
            .Returns(_ => (Expression<Func<LogicalDevice, bool>>)(d => !hiddenDevices.Contains(d.Id)));
        access.GetAccessibleScenesFilterAsync(editor, Arg.Any<CancellationToken>())
            .Returns(_ => (Expression<Func<Scene, bool>>)(scene => !hiddenScenes.Contains(scene.Id)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, editor.ToString())], "test"));
        currentUser.Principal.Returns(principal);
        access.FilterDevicesWithinPatScopeAsync(principal, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)call.ArgAt<IReadOnlyCollection<Guid>>(1).Where(id => tokenDevices?.Contains(id) ?? true).ToHashSet());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new SceneService(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), Substitute.For<IDeviceModelFindingQuery>(),
            Substitute.For<IServiceScopeFactory>(), authorizationService: access, currentUser: currentUser);
    }

    public void Dispose() => db.Dispose();

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("disable")]
    public async Task A_scene_hidden_from_the_editor_answers_not_found_and_is_left_as_it_was(string write)
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true)));
        hiddenScenes.Add(scene.Id);

        var act = Write(write, scene.Id);

        await act.Should().ThrowAsync<SceneNotFoundException>();
        var stored = await db.Scenes.AsNoTracking().SingleAsync(s => s.Id == scene.Id);
        stored.Name.Should().Be("Night");
        stored.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("disable")]
    public async Task A_scene_the_editor_can_see_takes_the_write(string write)
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true)));

        await Write(write, scene.Id)();

        var stored = await db.Scenes.AsNoTracking().SingleOrDefaultAsync(s => s.Id == scene.Id);
        switch (write)
        {
            case "update": stored!.Name.Should().Be("Renamed"); break;
            case "delete": stored.Should().BeNull(); break;
            default: stored!.IsEnabled.Should().BeFalse(); break;
        }
    }

    [Fact]
    public async Task A_new_scene_may_not_act_on_a_device_the_editor_cannot_control()
    {
        controllable.Remove(frontDoor);

        var act = () => sut.CreateSceneAsync(editor, Create("Leave", Action(lamp, false), Action(frontDoor, false)));

        await act.Should().ThrowAsync<ArgumentException>();
        (await db.Scenes.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_scene_created_outside_the_scene_routes_needs_scenes_manage()
    {
        access.EnsurePermissionAsync(editor, Reeve.Domain.Permissions.PermissionCodes.ScenesManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("scenes.manage")));

        var act = () => sut.EnsureCanCreateSceneAsync(editor, [lamp]);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task A_scene_created_outside_the_scene_routes_may_not_act_on_a_device_the_editor_cannot_control()
    {
        controllable.Remove(frontDoor);

        var uncontrolled = () => sut.EnsureCanCreateSceneAsync(editor, [lamp, frontDoor]);
        var unknown = () => sut.EnsureCanCreateSceneAsync(editor, [lamp, Guid.NewGuid()]);

        await uncontrolled.Should().ThrowAsync<ArgumentException>();
        await unknown.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_scene_created_outside_the_scene_routes_is_allowed_over_devices_the_editor_controls()
    {
        var act = () => sut.EnsureCanCreateSceneAsync(editor, [lamp, frontDoor]);

        await act.Should().NotThrowAsync();
        await access.Received(1).EnsurePermissionAsync(editor, Reeve.Domain.Permissions.PermissionCodes.ScenesManage, Arg.Any<CancellationToken>());
    }

    public static TheoryData<string> UncontrolledEdits => ["add", "change value", "turn bypass on"];

    [Theory]
    [MemberData(nameof(UncontrolledEdits))]
    public async Task An_edit_that_changes_what_a_scene_does_to_a_device_the_editor_cannot_control_is_refused(string edit)
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true), Action(frontDoor, true)));
        var other = SeedDevice("Garage");
        controllable.Remove(frontDoor);
        var request = edit switch
        {
            "add" => Update("Night", bypass: false, Action(lamp, true), Action(frontDoor, true), Action(other, true)),
            "change value" => Update("Night", bypass: false, Action(lamp, true), Action(frontDoor, false)),
            _ => Update("Night", bypass: true, Action(lamp, true), Action(frontDoor, true)),
        };
        if (edit == "add")
        {
            controllable.Remove(other);
        }

        var act = () => sut.UpdateSceneAsync(editor, scene.Id, request);

        await act.Should().ThrowAsync<ArgumentException>();
        var stored = await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Id == scene.Id);
        stored.BypassExecutorPermissions.Should().BeFalse();
        stored.DeviceActions.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_edit_that_leaves_an_uncontrolled_devices_action_as_it_was_is_accepted()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true), Action(frontDoor, true)));
        controllable.Remove(frontDoor);

        var updated = await sut.UpdateSceneAsync(editor, scene.Id,
            Update("Renamed", bypass: false, Action(lamp, false), Action(frontDoor, true)));

        updated.Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task Echoing_the_scene_as_read_back_with_a_new_name_is_accepted_over_an_uncontrolled_device()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true), Action(frontDoor, true)));
        controllable.Remove(frontDoor);
        var readBack = await sut.GetSceneAsync(editor, scene.Id);

        var updated = await sut.UpdateSceneAsync(editor, scene.Id, Update("Renamed", bypass: false,
            readBack.Actions.Select(a => new CreateSceneDeviceActionRequest(a.DeviceId, a.CapabilityKey, a.TargetValueJson)).ToArray()));

        updated.Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task A_rename_keeps_an_uncontrolled_devices_action_stored_in_another_spelling_and_a_changed_value_is_still_refused()
    {
        var sceneId = SeedSceneWithRespelledActions(lamp, frontDoor);
        controllable.Remove(frontDoor);

        var rename = await sut.UpdateSceneAsync(editor, sceneId, Update("Renamed", bypass: false, Action(lamp, true), Action(frontDoor, true)));
        var change = () => sut.UpdateSceneAsync(editor, sceneId, Update("Renamed", bypass: false, Action(lamp, true), Action(frontDoor, false)));

        rename.Name.Should().Be("Renamed");
        await change.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_token_limited_to_some_devices_cannot_add_another_device_or_turn_bypass_on()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Night", Action(lamp, true)));
        tokenDevices = [lamp];

        var addFrontDoor = () => sut.UpdateSceneAsync(editor, scene.Id, Update("Night", bypass: false, Action(lamp, true), Action(frontDoor, true)));
        var bypassOn = () => sut.UpdateSceneAsync(editor, scene.Id, Update("Night", bypass: true, Action(lamp, true)));
        var changeLamp = await sut.UpdateSceneAsync(editor, scene.Id, Update("Night", bypass: false, Action(lamp, false)));

        await addFrontDoor.Should().ThrowAsync<ArgumentException>();
        changeLamp.Actions.Should().ContainSingle();
        tokenDevices = [];
        await bypassOn.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Scene_details_leave_out_the_actions_on_a_device_hidden_from_the_reader()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Leave", Action(lamp, false), Action(frontDoor, false)));
        hiddenDevices.Add(frontDoor);

        var read = await sut.GetSceneAsync(editor, scene.Id);

        read.Actions.Should().ContainSingle().Which.DeviceId.Should().Be(lamp);
        read.Actions.Select(a => a.DeviceFriendlyName).Should().NotContain("Front door");
    }

    [Fact]
    public async Task The_scene_list_counts_only_the_actions_on_devices_the_reader_may_view()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Leave", Action(lamp, false), Action(frontDoor, false)));
        var before = (await sut.GetScenesAsync(editor)).Single(s => s.Id == scene.Id);
        hiddenDevices.Add(frontDoor);

        var after = (await sut.GetScenesAsync(editor)).Single(s => s.Id == scene.Id);

        before.ActionCount.Should().Be(2);
        after.ActionCount.Should().Be(1);
        before.DeviceIds.Should().BeEquivalentTo([lamp, frontDoor]);
        after.DeviceIds.Should().Equal(lamp);
    }

    [Fact]
    public async Task An_update_by_an_editor_who_cannot_see_a_device_keeps_its_actions_in_their_place()
    {
        var garage = SeedDevice("Garage");
        controllable.Add(garage);
        var scene = await sut.CreateSceneAsync(editor, Create("Leave", Action(lamp, false), Action(frontDoor, false), Action(garage, false)));
        hiddenDevices.Add(frontDoor);
        var readBack = await sut.GetSceneAsync(editor, scene.Id);

        var updated = await sut.UpdateSceneAsync(editor, scene.Id, Update("Renamed", bypass: false,
            [.. readBack.Actions.Select(a => new CreateSceneDeviceActionRequest(a.DeviceId, a.CapabilityKey, a.TargetValueJson)), Action(lamp, true)]));

        updated.Actions.Select(a => a.DeviceId).Should().Equal(lamp, garage, lamp);
        var stored = await db.Scenes.AsNoTracking().Include(s => s.DeviceActions).SingleAsync(s => s.Id == scene.Id);
        stored.OrderedDeviceActions.Select(a => a.LogicalDeviceId).Should().Equal(lamp, frontDoor, garage, lamp);
    }

    [Fact]
    public async Task Turning_bypass_on_is_refused_while_the_scene_acts_on_a_device_hidden_from_the_editor()
    {
        var scene = await sut.CreateSceneAsync(editor, Create("Leave", Action(lamp, false), Action(frontDoor, false)));
        hiddenDevices.Add(frontDoor);

        var act = () => sut.UpdateSceneAsync(editor, scene.Id, Update("Leave", bypass: true, Action(lamp, false)));

        await act.Should().ThrowAsync<ArgumentException>();
        var stored = await db.Scenes.AsNoTracking().SingleAsync(s => s.Id == scene.Id);
        stored.BypassExecutorPermissions.Should().BeFalse();
    }

    private Guid SeedSceneWithRespelledActions(params Guid[] devices)
    {
        var scene = new Scene(Guid.NewGuid(), "Night", null, null, null, isEnabled: true, editor, Now);
        foreach (var device in devices)
        {
            var canonical = JsonNode.Parse(Action(device, true).TargetValueJson)!.AsObject();
            var respelled = new JsonObject(canonical.Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, device, "light.isOn",
                respelled.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Now));
        }

        db.Scenes.Add(scene);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return scene.Id;
    }

    private Func<Task> Write(string write, Guid sceneId) => write switch
    {
        "update" => () => sut.UpdateSceneAsync(editor, sceneId, Update("Renamed", bypass: false, Action(lamp, true))),
        "delete" => () => sut.DeleteSceneAsync(editor, sceneId),
        _ => () => sut.SetSceneEnabledAsync(editor, sceneId, enabled: false),
    };

    private Guid SeedDevice(string name)
    {
        var id = Guid.NewGuid();
        var source = new DeviceSource(Guid.NewGuid(), $"ext-{id:N}", "Light", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(id, "Light", name, roomId: null, source, Now));
        db.SaveChanges();
        return id;
    }

    private static EffectiveDeviceAccessResponse Access(Guid deviceId, bool canControl, bool canView) =>
        new(deviceId, CanView: canView, CanControl: canView && canControl, ResolutionSource: "Test", OverrideMode: null);

    private static CreateSceneDeviceActionRequest Action(Guid deviceId, bool on) =>
        new(deviceId, "light.isOn", JsonSerializer.Serialize(DeviceCommandValue.Toggle("light.isOn", on), CapabilityDescriptorSerialization.Options));

    private static CreateSceneRequest Create(string name, params CreateSceneDeviceActionRequest[] actions) =>
        new(name, null, null, null, IsEnabled: true, actions);

    private static UpdateSceneRequest Update(string name, bool bypass, params CreateSceneDeviceActionRequest[] actions) =>
        new(name, null, null, null, IsEnabled: true, actions, BypassExecutorPermissions: bypass);
}
