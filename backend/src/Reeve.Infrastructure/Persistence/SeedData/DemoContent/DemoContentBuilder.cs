using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelFindings;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Persistence.SeedData.DemoContent;

public sealed partial class DemoContentBuilder(
    ReeveDbContext dbContext,
    ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext workflowDb,
    ReeveWorkflow.Editor.IWorkflowEditorTransaction workflowTransaction,
    ISystemClock systemClock,
    Reeve.Infrastructure.Automations.WorkflowDraftPublisher draftPublisher,
    ReeveWorkflow.Core.Hosting.IWorkflowDefinitionSecrets workflowSecrets,
    Reeve.Application.Auditing.IAuditWriter auditWriter,
    IAutomationService automations,
    Reeve.Infrastructure.BusinessEvents.IBusinessEvents businessEvents,
    ILogger<DemoContentBuilder> logger)
{
    private const string AwayModeScene = "Away Mode";
    private const string ReadingValueField = "ReadingValue";
    private const string GoodNightScene = "Good Night";
    private const string EveningSceneField = "EveningScene";
    private const string SingleClickEvent = "button.singleClick";
    private const string SetpointField = "Setpoint";
    private const string WelcomeHomeScene = "Welcome Home";
    private const string GoodMorningScene = "Good Morning";
    private const string PartyCounterHelper = "party_counter";
    private const string OutdoorLightField = "OutdoorLight";
    private const string CurtainsField = "Curtains";
    private const string BlindsField = "Blinds";
    private const string MorningSceneField = "MorningScene";
    private const string OpeningField = "Opening";
    private const string DelayMsField = "DelayMs";
    private const string WaitNodeId = "t_wait";
    private const string ValveField = "Valve";
    private const string EscapeLightField = "EscapeLight";
    private const string SirenIsOn = "siren.isOn";
    private const string SirenField = "Siren";
    private const string DeviceEventTrigger = "DeviceEvent";
    private const string StateChangeTrigger = "StateChange";
    private const string ThresholdField = "Threshold";
    private const string NotifyNodeId = "t_notify";
    private const string SetNodeId = "t_set";
    private const string RadiatorField = "Radiator";
    private const string NotifyBlock = "notify";
    private const string StringType = "String";
    private const string LevelField = "Level";
    private const string MessageField = "Message";
    private const string TitleField = "Title";
    private const string DurationMsField = "DurationMs";
    private const string LightField = "Light";
    private const string NumberType = "Number";
    private const string PositionField = "Position";
    private const string CoverField = "Cover";
    private const string ValueField = "Value";
    private const string TargetField = "Target";
    private const string SceneField = "Scene";
    private const string CoverPosition = "cover.position";
    private const string LightIsOn = "light.isOn";
    private const string LockState = "lock.lockState";
    private const string ClimatePreset = "climate.preset";
    private const string MediaPlayerCommand = "mediaplayer.command";
    private const string PartyModeScene = "Party Mode";
    private const string MovieNightScene = "Movie Night";
    private const string VacationModeHelper = "vacation_mode";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly string BooleanTarget = PropertyTargets.PropertyTerm(PropertyTargets.BooleanTerm);
    private static readonly string NumberTarget = PropertyTargets.PropertyTerm(PropertyTargets.NumberTerm);
    private static readonly string StringTarget = PropertyTargets.PropertyTerm(PropertyTargets.StringTerm);

    private static class D
    {
        public const string CeilingLight = "living-room-ceiling-light";
        public const string FloorLamp = "living-room-floor-lamp";
        public const string Blinds = "living-room-blinds";
        public const string MotionSensor = "living-room-motion-sensor";
        public const string BedroomClimateSensor = "bedroom-climate-sensor";
        public const string Tv = "living-room-tv";
        public const string Vacuum = "living-room-vacuum";
        public const string KitchenSpots = "kitchen-ceiling-spots";
        public const string CoffeeOutlet = "kitchen-coffee-outlet";
        public const string KitchenLeak = "kitchen-leak-sensor";
        public const string SmokeCo = "kitchen-smoke-co-alarm";
        public const string GasDetector = "kitchen-gas-detector";
        public const string BedsideLamp = "bedroom-bedside-lamp";
        public const string Trv = "bedroom-trv";
        public const string Curtains = "bedroom-curtains";
        public const string Humidifier = "bedroom-humidifier";
        public const string Dehumidifier = "bathroom-dehumidifier";
        public const string TowelRail = "bathroom-towel-rail";
        public const string WaterHeater = "bathroom-water-heater";
        public const string BathroomLeak = "bathroom-leak-sensor";
        public const string SmokeDetector = "hallway-smoke-detector";
        public const string Lock = "front-door-lock";
        public const string DoorContact = "front-door-contact";
        public const string SceneController = "hallway-scene-controller";
        public const string AlarmPanel = "hallway-alarm-panel";
        public const string GarageDoor = "garage-door";
        public const string OutdoorLight = "garden-outdoor-light";
        public const string WeatherStation = "garden-weather-station";
        public const string IrrigationValve = "garden-irrigation-valve";
        public const string Siren = "garden-siren";
        public const string EnergyMeter = "utility-energy-meter";
        public const string WaterMainValve = "utility-water-main-valve";
        public const string SoilProbe = "garden-soil-probe";
    }

    private DateTimeOffset now;
    private DemoContentTarget target = null!;
    private IReadOnlyDictionary<string, Guid> deviceIds = null!;
    private IReadOnlyDictionary<string, string> roomBySourceId = null!;
    private readonly List<Guid> writtenWorkflows = [];
    private readonly List<(Guid WorkflowId, ReeveWorkflow.Core.Hosting.WorkflowSecretAdmission Admission)> admissions = [];
    private (AutomationSeedContext Seed, IReadOnlyDictionary<Guid, Automation> Owned)? automationRebuild;

    public async Task BuildAsync(
        DemoContentTarget target,
        IReadOnlyDictionary<string, Guid> deviceIdsBySourceId,
        IReadOnlyDictionary<string, string> roomBySourceId,
        CancellationToken cancellationToken)
    {
        now = systemClock.UtcNow;
        this.target = target;
        deviceIds = deviceIdsBySourceId;
        this.roomBySourceId = roomBySourceId;

        writtenWorkflows.Clear();
        admissions.Clear();
        automationRebuild = null;

        await using (var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            await using (var workflowScope = await workflowTransaction.BeginAsync(cancellationToken))
            {
                await dbContext.Database.AdvisoryXactLockAsync(
                    AdvisoryLockKey.FromRaw(WorkflowSeedAdvisoryLock.Key), cancellationToken: cancellationToken);

                var rooms = await EnsureRoomsAndAssignDevicesAsync(cancellationToken);
                var helperIds = await CreateHelpersAsync(cancellationToken);
                var sceneIds = await CreateScenesAsync(cancellationToken);
                await CreateAutomationsAsync(helperIds, sceneIds, cancellationToken);
                await CreateDashboardsAsync(rooms, helperIds, sceneIds, cancellationToken);
                await CreateWholeSupplyMeterAsync(cancellationToken);
                await SetFavoritesAsync(cancellationToken);

                await workflowScope.CommitAsync(cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }

        foreach (var (workflowId, admission) in admissions)
        {
            await Reeve.Infrastructure.Automations.WorkflowSecretBindingAudit.WriteAsync(
                auditWriter, target.WorkflowOwnerUserId, workflowId, admission.BoundReferences, admission.DroppedReferences, cancellationToken);
        }

        if (automationRebuild is (var rebuildSeed, var owned)) await RebuildBrokenDemoAutomationsAsync(rebuildSeed, owned, cancellationToken);

        var publications = await draftPublisher.PublishAsync(target.WorkflowOwnerUserId, writtenWorkflows);
        LogContentBuilt(logger, target.HomeId, deviceIds.Count);

        var unpublished = publications.Where(p => !p.VersionPublished).ToList();
        if (unpublished.Count > 0)
        {
            throw new InvalidOperationException("Demo workflows were left drafts: " + string.Join("; ", unpublished.Select(p =>
                $"{p.WorkflowId} ({p.Outcome}): " + string.Join(", ", p.Diagnostics.Select(d => $"{d.RuleId}: {d.Message}")))));
        }
    }

    private async Task CreateWholeSupplyMeterAsync(CancellationToken cancellationToken)
    {
        if (!deviceIds.TryGetValue(D.EnergyMeter, out var deviceId)
            || await dbContext.UtilityMeters.AnyAsync(m => m.UtilityType == Reeve.Domain.Entities.UtilityType.Electricity, cancellationToken))
        {
            return;
        }

        dbContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Demo house meter", Reeve.Domain.Entities.UtilityType.Electricity, deviceId, "sensor.energy",
            "watt_hour", Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, locationId: null, parentMeterId: null, includeInCalculations: true,
            description: null, now, measuresWholeSupply: true));
    }

    internal async Task SeedWorkflowLibraryForStructureTestAsync(DemoContentTarget target, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, Guid>? inventory = null)
    {
        now = systemClock.UtcNow;
        this.target = target;
        deviceIds = inventory ?? AlwaysResolveGuidMap.Instance;
        roomBySourceId = AlwaysResolveStringMap.Instance;
        await CreateAutomationsAsync(AlwaysResolveGuidMap.Instance, AlwaysResolveGuidMap.Instance, cancellationToken);
    }

    private sealed class AlwaysResolveGuidMap : IReadOnlyDictionary<string, Guid>
    {
        public static readonly AlwaysResolveGuidMap Instance = new();
        public Guid this[string key] => Guid.Empty;
        public bool TryGetValue(string key, out Guid value) { value = Guid.Empty; return true; }
        public bool ContainsKey(string key) => true;
        public IEnumerable<string> Keys => Array.Empty<string>();
        public IEnumerable<Guid> Values => Array.Empty<Guid>();
        public int Count => 0;
        public IEnumerator<KeyValuePair<string, Guid>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, Guid>>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class AlwaysResolveStringMap : IReadOnlyDictionary<string, string>
    {
        public static readonly AlwaysResolveStringMap Instance = new();
        public string this[string key] => string.Empty;
        public bool TryGetValue(string key, out string value) { value = string.Empty; return true; }
        public bool ContainsKey(string key) => true;
        public IEnumerable<string> Keys => Array.Empty<string>();
        public IEnumerable<string> Values => Array.Empty<string>();
        public int Count => 0;
        public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static readonly Dictionary<string, (int Sort, string Icon)> RoomMeta = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Living Room"] = (0, "sofa"),
        ["Kitchen"] = (1, "utensils"),
        ["Bedroom"] = (2, "bed"),
        ["Bathroom"] = (3, "bath"),
        ["Hallway"] = (4, "door-open"),
        ["Office"] = (5, "briefcase"),
        ["Garage"] = (6, "warehouse"),
        ["Garden"] = (7, "tree"),
        ["Utility"] = (8, "wrench"),
    };

    private async Task<IReadOnlyDictionary<string, Guid>> EnsureRoomsAndAssignDevicesAsync(CancellationToken cancellationToken)
    {
        var existingRooms = await dbContext.Rooms
            .Where(r => r.HomeId == target.HomeId)
            .ToListAsync(cancellationToken);
        var roomIdByName = existingRooms.ToDictionary(r => r.Name, r => r.Id, Room.NameComparer);

        foreach (var roomName in roomBySourceId.Values.Distinct(Room.NameComparer))
        {
            if (roomIdByName.ContainsKey(roomName))
            {
                continue;
            }

            var (sort, icon) = RoomMeta.TryGetValue(roomName, out var meta) ? meta : (99, "cube");
            var room = new Room(Guid.NewGuid(), target.HomeId, roomName, sort, icon, now);
            dbContext.Rooms.Add(room);
            roomIdByName[roomName] = room.Id;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        var logicalDevices = await dbContext.LogicalDevices
            .Where(d => deviceIds.Values.Contains(d.Id))
            .ToListAsync(cancellationToken);
        var deviceById = logicalDevices.ToDictionary(d => d.Id);
        var assignedAt = systemClock.UtcNow;

        foreach (var (sourceId, deviceId) in deviceIds)
        {
            if (!roomBySourceId.TryGetValue(sourceId, out var roomName) ||
                !roomIdByName.TryGetValue(roomName, out var roomId) ||
                !deviceById.TryGetValue(deviceId, out var device))
            {
                continue;
            }

            if (device.RoomId is null)
            {
                device.AssignRoom(roomId, assignedAt);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return roomIdByName;
    }

    private async Task<IReadOnlyDictionary<string, Guid>> CreateHelpersAsync(CancellationToken cancellationToken)
    {
        var names = new[] { VacationModeHelper, "guest_mode", PartyCounterHelper };
        var existing = (await dbContext.Helpers.Where(h => names.Contains(h.Name)).ToListAsync(cancellationToken))
            .GroupBy(h => h.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);

        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);

        void Helper(HelperType type, string name, string displayName, string valueJson, string configJson, string? attachSourceId = null)
        {
            if (existing.TryGetValue(name, out var existingId))
            {
                ids[name] = existingId;
                return;
            }

            var id = Guid.NewGuid();
            ids[name] = id;
            var attachId = attachSourceId is not null && deviceIds.TryGetValue(attachSourceId, out var did) ? did : (Guid?)null;
            dbContext.Helpers.Add(new Helper(id, type, name, displayName, valueJson, configJson, attachId, target.OwnerUserId, now));
        }

        Helper(HelperType.Boolean, VacationModeHelper, "Vacation mode", "false", "{}");
        Helper(HelperType.Boolean, "guest_mode", "Guest mode", "false", "{}");
        Helper(HelperType.Counter, PartyCounterHelper, "Party counter", "0", "{}", D.SceneController);

        await dbContext.SaveChangesAsync(cancellationToken);
        return ids;
    }

    private void RebuildSceneActions(Scene existingScene, Action<SceneActions> build)
    {
        var previous = existingScene.DeviceActions.ToList();
        var added = new List<SceneDeviceAction>();
        var rebuilt = new SceneActions(existingScene, existingScene.Id, now, Resolve, added.Add);
        build(rebuilt);
        if (added.Count == 0) return;
        foreach (var action in previous) existingScene.RemoveDeviceAction(action.Id);
        for (var position = 0; position < added.Count; position++) added[position].Position = position;
        dbContext.SceneDeviceActions.RemoveRange(previous);
        dbContext.SceneDeviceActions.AddRange(added);
    }

    private async Task<IReadOnlyDictionary<string, Guid>> CreateScenesAsync(CancellationToken cancellationToken)
    {
        var sceneNames = new[]
        {
            MovieNightScene, GoodMorningScene, GoodNightScene, AwayModeScene,
            PartyModeScene, "Focus Time", "Romantic Dinner", WelcomeHomeScene,
        };
        var demoSceneIds = sceneNames.ToDictionary(name => name, DemoContentIds.Scene, StringComparer.Ordinal);
        var demoIds = demoSceneIds.Values.ToArray();
        var existingScenes = await dbContext.Scenes.Include(s => s.DeviceActions)
            .Where(s => sceneNames.Contains(s.Name) || demoIds.Contains(s.Id)).ToListAsync(cancellationToken);
        var demoOwned = existingScenes.Where(s => demoIds.Contains(s.Id)).ToDictionary(s => s.Id);
        var byName = existingScenes.GroupBy(s => s.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var broken = await MissingReferenceReader.ForScenesAsync(dbContext, demoOwned.Values.SelectMany(s => s.DeviceActions), cancellationToken);

        var sceneIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var rebuiltIds = new List<Guid>();

        void Scene(string name, string description, string icon, string color, Action<SceneActions> build)
        {
            if (demoOwned.TryGetValue(demoSceneIds[name], out var existingScene))
            {
                sceneIds[name] = existingScene.Id;
                if (!broken.Contains(existingScene.Id)) return;
                RebuildSceneActions(existingScene, build);
                rebuiltIds.Add(existingScene.Id);
                return;
            }

            if (byName.TryGetValue(name, out var other))
            {
                sceneIds[name] = other.Id;
                return;
            }

            var id = demoSceneIds[name];
            sceneIds[name] = id;
            var scene = new Scene(id, name, description, icon, color, true, target.OwnerUserId, now);
            var actions = new SceneActions(scene, id, now, Resolve);
            build(actions);
            if (actions.Count > 0)
            {
                dbContext.Scenes.Add(scene);
            }
        }

        Scene(MovieNightScene, "Dim warm light, blinds down, movie on", "clapperboard", "#6366f1", a =>
        {
            a.On(D.CeilingLight); a.Brightness(D.CeilingLight, 15); a.Color(D.CeilingLight, 255, 147, 41);
            a.Off(D.FloorLamp); a.SwitchOff(D.KitchenSpots);
            a.Position(D.Blinds, 0);
            a.Number(D.Tv, "mediaplayer.volume", 35); a.Token(D.Tv, MediaPlayerCommand, "play");
        });

        Scene(GoodMorningScene, "Warm light, curtains open, comfort heat, radio on", "sunrise", "#f59e0b", a =>
        {
            a.On(D.BedsideLamp); a.ColorTemp(D.BedsideLamp, 2700); a.Brightness(D.BedsideLamp, 60);
            a.Position(D.Curtains, 100);
            a.Token(D.Trv, ClimatePreset, "comfort"); a.Number(D.Trv, "climate.targetTemperature", 22);
            a.SwitchOn(D.KitchenSpots);
            a.OpenEnum(D.Tv, "mediaplayer.source", "Radio");
        });

        Scene(GoodNightScene, "Everything off, doors locked, alarm armed, 5% nightlight", "moon", "#312e81", a =>
        {
            a.Off(D.CeilingLight); a.Off(D.FloorLamp); a.SwitchOff(D.KitchenSpots); a.SwitchOff(D.TowelRail);
            a.On(D.BedsideLamp); a.Brightness(D.BedsideLamp, 5); a.ColorTemp(D.BedsideLamp, 2200);
            a.Position(D.Blinds, 0); a.Position(D.Curtains, 0);
            a.Token(D.Tv, MediaPlayerCommand, "stop");
            a.Token(D.Lock, LockState, "locked");
            a.Token(D.AlarmPanel, "alarmcontrolpanel.state", "armed_night");
            a.Token(D.Trv, ClimatePreset, "eco");
        });

        Scene(AwayModeScene, "Locks, arms, drops heating — and sends the vacuum to work", "shield", "#0ea5e9", a =>
        {
            a.Off(D.CeilingLight); a.Off(D.FloorLamp); a.SwitchOff(D.KitchenSpots); a.Off(D.BedsideLamp); a.Off(D.OutdoorLight);
            a.Token(D.Trv, ClimatePreset, "away");
            a.Token(D.Lock, LockState, "locked");
            a.Token(D.AlarmPanel, "alarmcontrolpanel.state", "armed_away");
            a.Position(D.Blinds, 0);
            a.Token(D.Tv, MediaPlayerCommand, "stop");
            a.WaterHeaterOff(D.WaterHeater);
            a.Token(D.Vacuum, "vacuum.command", "start");
        });

        Scene(PartyModeScene, "Colour-cycling lights and music up", "party-popper", "#ec4899", a =>
        {
            a.On(D.CeilingLight); a.Brightness(D.CeilingLight, 100); a.OpenEnum(D.CeilingLight, "light.effect", "colorloop");
            a.On(D.FloorLamp); a.Brightness(D.FloorLamp, 80);
            a.SwitchOn(D.KitchenSpots);
            a.Number(D.Tv, "mediaplayer.volume", 70); a.OpenEnum(D.Tv, "mediaplayer.source", "Spotify"); a.Token(D.Tv, MediaPlayerCommand, "play");
        });

        Scene("Focus Time", "Cool, bright light and daylight in", "target", "#10b981", a =>
        {
            a.On(D.CeilingLight); a.ColorTemp(D.CeilingLight, 5000); a.Brightness(D.CeilingLight, 100);
            a.On(D.FloorLamp); a.Brightness(D.FloorLamp, 100);
            a.Position(D.Blinds, 100);
            a.Token(D.Tv, MediaPlayerCommand, "pause");
            a.Number(D.Trv, "climate.targetTemperature", 21);
        });

        Scene("Romantic Dinner", "Low warm light, soft music", "heart", "#e11d48", a =>
        {
            a.On(D.CeilingLight); a.Brightness(D.CeilingLight, 20); a.Color(D.CeilingLight, 180, 60, 120);
            a.On(D.FloorLamp); a.Brightness(D.FloorLamp, 15);
            a.SwitchOn(D.KitchenSpots);
            a.Position(D.Blinds, 40);
            a.Number(D.Tv, "mediaplayer.volume", 20); a.Token(D.Tv, MediaPlayerCommand, "play");
        });

        Scene(WelcomeHomeScene, "Lights up, door unlocked, alarm off", "door-open", "#f97316", a =>
        {
            a.On(D.CeilingLight); a.Brightness(D.CeilingLight, 80);
            a.SwitchOn(D.KitchenSpots);
            a.Token(D.Lock, LockState, "unlocked");
            a.Token(D.AlarmPanel, "alarmcontrolpanel.state", "disarmed");
            a.Token(D.Trv, ClimatePreset, "comfort");
            a.On(D.OutdoorLight);
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        await MissingReferenceNotes.NoteAsync(dbContext, null, businessEvents, HomeObjectKind.Scene, rebuiltIds, now, cancellationToken);
        return sceneIds;
    }

    private sealed class SceneActions(Scene scene, Guid sceneId, DateTimeOffset now, Func<string, Guid?> resolve,
        Action<SceneDeviceAction>? track = null)
    {
        public int Count { get; private set; }

        private void Add(string sourceId, string capabilityKey, string valueJson)
        {
            if (resolve(sourceId) is not { } deviceId)
            {
                return;
            }

            var action = new SceneDeviceAction(Guid.NewGuid(), sceneId, deviceId, capabilityKey, valueJson, now);
            scene.AddDeviceAction(action);
            track?.Invoke(action);
            Count++;
        }

        public void On(string s) => Add(s, LightIsOn, Toggle(true));
        public void Off(string s) => Add(s, LightIsOn, Toggle(false));
        public void Brightness(string s, int pct) => Add(s, "light.brightness", Num(pct));
        public void ColorTemp(string s, int kelvin) => Add(s, "light.colorTemperature", Num(kelvin));
        public void Color(string s, int r, int g, int b) => Add(s, "light.color", ColorJson(r, g, b));
        public void SwitchOn(string s) => Add(s, "switch.channels[0].isOn", Toggle(true));
        public void SwitchOff(string s) => Add(s, "switch.channels[0].isOn", Toggle(false));
        public void WaterHeaterOff(string s) => Add(s, "waterheater.isOn", Toggle(false));
        public void Position(string s, int pct) => Add(s, CoverPosition, Num(pct));
        public void Number(string s, string key, double v) => Add(s, key, Num(v));
        public void Token(string s, string key, string token) => Add(s, key, TokenJson(token));
        public void OpenEnum(string s, string key, string text) => Add(s, key, OpenEnumJson(text));
    }

    private async Task CreateAutomationsAsync(
        IReadOnlyDictionary<string, Guid> helperIds,
        IReadOnlyDictionary<string, Guid> sceneIds,
        CancellationToken cancellationToken)
    {
        var owner = target.WorkflowOwnerUserId;
        var existingWorkflows = (await workflowDb.Workflows.Select(w => w.Name).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existingAutomations = (await dbContext.Automations.Select(a => a.Name).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var seed = new AutomationSeedContext(existingWorkflows, existingAutomations);

        var B = DemoWorkflowBuilders.WorkflowInputId;

        var wRunScene = CreateWorkflow(seed, "Run a scene",
            "Activates the scene you pass in. The reusable atom every remote/button automation drives.",
            DemoWorkflowBuilders.Definition(
                new[] { DemoWorkflowBuilders.ActivateSceneNode("n1", 360) },
                new[] { DemoWorkflowBuilders.Edge(B, "n1", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))) }),
            DemoWorkflowBuilders.InputParams((SceneField, SceneField)));

        var wSetSwitch = CreateWorkflow(seed, "Set a switch",
            "Sets a switch/light on or off. Device + desired on-state flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { DemoWorkflowBuilders.SetPropertyNode("n1", PropertyTargets.BooleanTerm, 360) },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1",
                        (TargetField, DemoWorkflowBuilders.FromInput("Device")),
                        (ValueField, DemoWorkflowBuilders.FromInput("On"))),
                }),
            DemoWorkflowBuilders.InputParams(("Device", BooleanTarget), ("On", "Boolean")));

        var wSetCover = CreateWorkflow(seed, "Set a cover",
            "Moves a cover to a target position (0–100). Cover + position flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { DemoWorkflowBuilders.SetPropertyNode("n1", PropertyTargets.NumberTerm, 360) },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1",
                        (TargetField, DemoWorkflowBuilders.FromInput(CoverField)),
                        (ValueField, DemoWorkflowBuilders.FromInput(PositionField))),
                }),
            DemoWorkflowBuilders.InputParams((CoverField, NumberTarget), (PositionField, NumberType)));

        CreateWorkflow(seed, "Pulse a light",
            "Turns a light on, waits, then off — a momentary pulse. Light + duration flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[]
                {
                    DemoWorkflowBuilders.SetPropertyNode("on", PropertyTargets.BooleanTerm, 360),
                    DemoWorkflowBuilders.WaitNode("wait", 0, passthrough: [LightField], 720),
                    DemoWorkflowBuilders.SetPropertyNode("off", PropertyTargets.BooleanTerm, 1080),
                },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "on",
                        (TargetField, DemoWorkflowBuilders.FromInput(LightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "wait",
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DurationMsField)),
                        (LightField, DemoWorkflowBuilders.FromInput(LightField))),
                    DemoWorkflowBuilders.Edge("on", "wait"),
                    DemoWorkflowBuilders.Edge("wait", "off",
                        (TargetField, DemoWorkflowBuilders.FromOutput(LightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(false))),
                }),
            DemoWorkflowBuilders.InputParams((LightField, BooleanTarget), (DurationMsField, "Int")));

        var wSendAlert = CreateWorkflow(seed, "Send an alert",
            "Sends a notification. Title, message and level flow in as inputs — the generic alert atom.",
            DemoWorkflowBuilders.Definition(
                new[] { DemoWorkflowBuilders.NotifyNode("n1", string.Empty, string.Empty, "info", 360) },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1",
                        (TitleField, DemoWorkflowBuilders.FromInput(TitleField)),
                        (MessageField, DemoWorkflowBuilders.FromInput(MessageField)),
                        (LevelField, DemoWorkflowBuilders.FromInput(LevelField))),
                }),
            DemoWorkflowBuilders.InputParams((TitleField, StringType), (MessageField, StringType), (LevelField, StringType)));

        var wDoorbell = CreateWorkflow(seed, "Doorbell",
            "Announces a door press: sends a notification, then pulses a light. Light + duration flow in.",
            DemoWorkflowBuilders.Definition(
                new[]
                {
                    DemoWorkflowBuilders.NotifyNode(NotifyBlock, "Doorbell", "Someone is at the front door.", "info", 360,
                        passthrough: [LightField, DurationMsField]),
                    DemoWorkflowBuilders.SetPropertyNode("on", PropertyTargets.BooleanTerm, 720,
                        passthrough: [LightField, DurationMsField]),
                    DemoWorkflowBuilders.WaitNode("wait", 0, passthrough: [LightField], 1080),
                    DemoWorkflowBuilders.SetPropertyNode("off", PropertyTargets.BooleanTerm, 1440),
                },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, NotifyBlock,
                        (LightField, DemoWorkflowBuilders.FromInput(LightField)),
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DurationMsField))),
                    DemoWorkflowBuilders.Edge(NotifyBlock, "on",
                        (TargetField, DemoWorkflowBuilders.FromOutput(LightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true)),
                        (LightField, DemoWorkflowBuilders.FromOutput(LightField)),
                        (DurationMsField, DemoWorkflowBuilders.FromOutput(DurationMsField))),
                    DemoWorkflowBuilders.Edge("on", "wait",
                        (DurationMsField, DemoWorkflowBuilders.FromOutput(DurationMsField)),
                        (LightField, DemoWorkflowBuilders.FromOutput(LightField))),
                    DemoWorkflowBuilders.Edge("wait", "off",
                        (TargetField, DemoWorkflowBuilders.FromOutput(LightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(false))),
                }),
            DemoWorkflowBuilders.InputParams((LightField, BooleanTarget), (DurationMsField, "Int")));

        var wClimateGuard = CreateWorkflow(seed, "Climate guard (radiator)",
            "When a room sensor reads above a threshold, sets a radiator's target temperature and notifies. " +
            "Sensor, threshold, radiator and setpoint flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[]
                {
                    DemoWorkflowBuilders.GetPropertyNode("read", PropertyTargets.NumberTerm, 360),
                    DemoWorkflowBuilders.IfElseNode("ifn",
                        "expr: ${previous.read.Value} > ${parameter.Threshold}",
                        passthrough: [RadiatorField, SetpointField, ReadingValueField],
                        then: (
                            new List<object>
                            {
                                DemoWorkflowBuilders.SubCanvasInputNode(),
                                DemoWorkflowBuilders.SetPropertyNode(SetNodeId, PropertyTargets.NumberTerm, 360),
                                DemoWorkflowBuilders.NotifyNode(NotifyNodeId, "Bedroom warm",
                                    "expr: \"Bedroom is \" + toString(round((${parameter.ReadingValue} ?? 0) * 10) / 10) + \"°C — easing the radiator.\"",
                                    "info", 720),
                            },
                            new List<object>
                            {
                                DemoWorkflowBuilders.Edge(B, SetNodeId,
                                    (TargetField, DemoWorkflowBuilders.FromInput(RadiatorField)),
                                    (ValueField, DemoWorkflowBuilders.FromInput(SetpointField))),
                                DemoWorkflowBuilders.Edge(SetNodeId, NotifyNodeId),
                            }),
                        els: null,
                        720),
                },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "read", (TargetField, DemoWorkflowBuilders.FromInput("Sensor"))),
                    DemoWorkflowBuilders.Edge(B, "ifn",
                        (RadiatorField, DemoWorkflowBuilders.FromInput(RadiatorField)),
                        (SetpointField, DemoWorkflowBuilders.FromInput(SetpointField))),
                    DemoWorkflowBuilders.Edge("read", "ifn", (ReadingValueField, DemoWorkflowBuilders.FromOutput(ValueField))),
                }),
            DemoWorkflowBuilders.InputParams(
                ("Sensor", NumberTarget), (ThresholdField, NumberType), (RadiatorField, NumberTarget), (SetpointField, NumberType)));

        var wEnergyGuard = CreateWorkflow(seed, "Energy guard (shed load)",
            "When a power meter reads above a threshold, switches a load off and notifies. " +
            "Meter, threshold and load flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[]
                {
                    DemoWorkflowBuilders.GetPropertyNode("read", PropertyTargets.NumberTerm, 360),
                    DemoWorkflowBuilders.IfElseNode("ifn",
                        "expr: ${previous.read.Value} > ${parameter.Threshold}",
                        passthrough: ["Load", ReadingValueField],
                        then: (
                            new List<object>
                            {
                                DemoWorkflowBuilders.SubCanvasInputNode(),
                                DemoWorkflowBuilders.SetPropertyNode(SetNodeId, PropertyTargets.BooleanTerm, 360),
                                DemoWorkflowBuilders.NotifyNode(NotifyNodeId, "High power",
                                    "expr: \"Power is \" + toString(round(${parameter.ReadingValue} ?? 0)) + \"W — shedding a load.\"",
                                    "warning", 720),
                            },
                            new List<object>
                            {
                                DemoWorkflowBuilders.Edge(B, SetNodeId,
                                    (TargetField, DemoWorkflowBuilders.FromInput("Load")),
                                    (ValueField, DemoWorkflowBuilders.Literal(false))),
                                DemoWorkflowBuilders.Edge(SetNodeId, NotifyNodeId),
                            }),
                        els: null,
                        720),
                },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "read", (TargetField, DemoWorkflowBuilders.FromInput("Meter"))),
                    DemoWorkflowBuilders.Edge(B, "ifn", ("Load", DemoWorkflowBuilders.FromInput("Load"))),
                    DemoWorkflowBuilders.Edge("read", "ifn", (ReadingValueField, DemoWorkflowBuilders.FromOutput(ValueField))),
                }),
            DemoWorkflowBuilders.InputParams(
                ("Meter", NumberTarget), (ThresholdField, NumberType), ("Load", BooleanTarget)));

        var wMotionLight = CreateWorkflow(seed, "Motion light (when dark)",
            "When a sensor's illuminance is below a threshold, switches a light on. " +
            "Motion sensor, the dark-below lux threshold and the light flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[]
                {
                    DemoWorkflowBuilders.GetPropertyNode("read", PropertyTargets.NumberTerm, 360),
                    DemoWorkflowBuilders.IfElseNode("ifn",
                        "expr: ${previous.read.Value} < ${parameter.DarkBelow}",
                        passthrough: [LightField],
                        then: (
                            new List<object>
                            {
                                DemoWorkflowBuilders.SubCanvasInputNode(),
                                DemoWorkflowBuilders.SetPropertyNode(SetNodeId, PropertyTargets.BooleanTerm, 360),
                            },
                            new List<object>
                            {
                                DemoWorkflowBuilders.Edge(B, SetNodeId,
                                    (TargetField, DemoWorkflowBuilders.FromInput(LightField)),
                                    (ValueField, DemoWorkflowBuilders.Literal(true))),
                            }),
                        els: null,
                        720),
                },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "read", (TargetField, DemoWorkflowBuilders.FromInput("MotionSensor"))),
                    DemoWorkflowBuilders.Edge(B, "ifn", (LightField, DemoWorkflowBuilders.FromInput(LightField))),
                    DemoWorkflowBuilders.Edge("read", "ifn"),
                }),
            DemoWorkflowBuilders.InputParams(
                ("MotionSensor", NumberTarget), ("DarkBelow", NumberType), (LightField, BooleanTarget)));

        var vacationHelper = helperIds.GetValueOrDefault(VacationModeHelper);

        Bind(seed, "Vacation mode armed", "Pushes a heads-up notification when vacation mode turns on.",
            wSendAlert,
            Binding(
                (TitleField, "Vacation mode armed"),
                (MessageField, "Vacation mode is on. Enjoy your trip!"),
                (LevelField, "info")),
            enabled: true,
            new (string, string?)[] { (StateChangeTrigger, HelperStateChangeCfg(vacationHelper, "true")) });

        Bind(seed, "Doorbell", "Announces a doorbell press: notify, then flash the outdoor light.",
            wDoorbell,
            Binding(
                (LightField, PropertyBinding(D.OutdoorLight, LightIsOn)),
                (DurationMsField, 3000)),
            enabled: true,
            new (string, string?)[] { ("Webhook", Cfg(new { webhookId = "demo-doorbell" })) });

        Bind(seed, "Remote 1 → Welcome Home", "Scene controller button 1 runs the Welcome Home scene.",
            wRunScene,
            Binding((SceneField, sceneIds[WelcomeHomeScene].ToString())),
            enabled: true,
            new[] { (DeviceEventTrigger, DeviceEventCfg(D.SceneController, SingleClickEvent, 0)) });

        Bind(seed, "Remote 2 → Good Night", "Scene controller button 2 runs the Good Night scene.",
            wRunScene,
            Binding((SceneField, sceneIds[GoodNightScene].ToString())),
            enabled: true,
            new[] { (DeviceEventTrigger, DeviceEventCfg(D.SceneController, SingleClickEvent, 1)) });

        Bind(seed, "Remote 4 → Away Mode", "Scene controller button 4 runs the Away Mode scene.",
            wRunScene,
            Binding((SceneField, sceneIds[AwayModeScene].ToString())),
            enabled: true,
            new[] { (DeviceEventTrigger, DeviceEventCfg(D.SceneController, SingleClickEvent, 3)) });

        Bind(seed, "Bedroom too warm → ease the radiator",
            "Every half hour, if the bedroom sensor reads above 20 °C, eases the radiator's setpoint to 18 °C.",
            wClimateGuard,
            Binding(
                ("Sensor", PropertyBinding(D.BedroomClimateSensor, "sensor.temperature")),
                (ThresholdField, 20),
                (RadiatorField, PropertyBinding(D.Trv, "climate.targetTemperature")),
                (SetpointField, 18)),
            enabled: true,
            new (string, string?)[] { ("Cron", Cfg(new { cronExpression = "*/30 * * * *" })) });

        Bind(seed, "High power → shed load",
            "Every quarter hour, if the energy meter reads above 3000 W, switches the water heater off.",
            wEnergyGuard,
            Binding(
                ("Meter", PropertyBinding(D.EnergyMeter, "sensor.power")),
                (ThresholdField, 3000),
                ("Load", PropertyBinding(D.WaterHeater, "waterheater.isOn"))),
            enabled: true,
            new (string, string?)[] { ("Cron", Cfg(new { cronExpression = "*/15 * * * *" })) });

        Bind(seed, "Motion → light when dark",
            "When motion is detected and it's darker than 40 lux, switches the floor lamp on.",
            wMotionLight,
            Binding(
                ("MotionSensor", PropertyBinding(D.MotionSensor, "sensor.illuminance")),
                ("DarkBelow", 40),
                (LightField, PropertyBinding(D.FloorLamp, LightIsOn))),
            enabled: true,
            new[] { (StateChangeTrigger, StateChangeCfg(D.MotionSensor, "sensor.motionDetected", "true")) });

        var siren = DemoWorkflowBuilders.SetPropertyNode("n1", PropertyTargets.BooleanTerm, 360);
        var notify = DemoWorkflowBuilders.NotifyNode("n2", string.Empty, string.Empty, "error", 720);
        var wThreatResponse = CreateWorkflow(seed, "Threat response",
            "Activates the siren and sends an error notification. Siren, title and message flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new object[] { siren, notify },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1",
                        (TargetField, DemoWorkflowBuilders.FromInput(SirenField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "n2",
                        (TitleField, DemoWorkflowBuilders.FromInput(TitleField)),
                        (MessageField, DemoWorkflowBuilders.FromInput(MessageField))),
                    DemoWorkflowBuilders.Edge("n1", "n2"),
                }),
            DemoWorkflowBuilders.InputParams((SirenField, BooleanTarget), (TitleField, StringType), (MessageField, StringType)));

        Bind(seed, "Gas leak response",
            "When a gas leak is detected, activates the siren and sends an error notification.",
            wThreatResponse,
            Binding(
                (SirenField, PropertyBinding(D.Siren, SirenIsOn)),
                (TitleField, "Gas leak detected!"),
                (MessageField, "A gas leak was detected — the siren is sounding.")),
            enabled: true,
            new[] { (StateChangeTrigger, StateChangeCfg(D.GasDetector, "gasdetector.gasDetected", "true")) });

        Bind(seed, "CO alarm response",
            "When CO is detected, activates the siren and sends an error notification.",
            wThreatResponse,
            Binding(
                (SirenField, PropertyBinding(D.Siren, SirenIsOn)),
                (TitleField, "Carbon monoxide alarm!"),
                (MessageField, "CO detected — the siren is sounding.")),
            enabled: true,
            new[] { (StateChangeTrigger, StateChangeCfg(D.SmokeCo, "smokecodetector.coDetected", "true")) });

        var ifn = DemoWorkflowBuilders.IfElseNode("ifn",
            "expr: ${now.localHour} >= 22 || ${now.localHour} < 6",
            passthrough: [SceneField, SirenField, EscapeLightField, CoverField, "Lock"],
            then: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.ActivateSceneNode("n_scene", 360),
                    DemoWorkflowBuilders.SetPropertyNode("n_siren", PropertyTargets.BooleanTerm, 720),
                    DemoWorkflowBuilders.SetPropertyNode("n_light", PropertyTargets.BooleanTerm, 1080),
                    DemoWorkflowBuilders.SetPropertyNode("n_cover", PropertyTargets.NumberTerm, 1440),
                    DemoWorkflowBuilders.SetPropertyNode("n_lock", PropertyTargets.StringTerm, 1800),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, "n_scene", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))),
                    DemoWorkflowBuilders.Edge(B, "n_siren",
                        (TargetField, DemoWorkflowBuilders.FromInput(SirenField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "n_light",
                        (TargetField, DemoWorkflowBuilders.FromInput(EscapeLightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "n_cover",
                        (TargetField, DemoWorkflowBuilders.FromInput(CoverField)),
                        (ValueField, DemoWorkflowBuilders.Literal(100))),
                    DemoWorkflowBuilders.Edge(B, "n_lock",
                        (TargetField, DemoWorkflowBuilders.FromInput("Lock")),
                        (ValueField, DemoWorkflowBuilders.Literal("unlocked"))),
                }),
            els: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.ActivateSceneNode("d_scene", 360),
                    DemoWorkflowBuilders.SetPropertyNode("d_siren", PropertyTargets.BooleanTerm, 720),
                    DemoWorkflowBuilders.SetPropertyNode("d_lock", PropertyTargets.StringTerm, 1080),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, "d_scene", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))),
                    DemoWorkflowBuilders.Edge(B, "d_siren",
                        (TargetField, DemoWorkflowBuilders.FromInput(SirenField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "d_lock",
                        (TargetField, DemoWorkflowBuilders.FromInput("Lock")),
                        (ValueField, DemoWorkflowBuilders.Literal("unlocked"))),
                }),
            360);
        var wEmergencyVisual = CreateWorkflow(seed, "Emergency response (visual)",
            "A time-of-day-aware emergency response built as a single IfElse: at night it activates the scene, " +
            "sounds the siren, turns the escape light on, opens the cover and unlocks the door; by day it " +
            "activates the scene, sounds the siren and unlocks the door. Scene, siren, escape light, cover and " +
            "lock flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { ifn },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "ifn",
                        (SceneField, DemoWorkflowBuilders.FromInput(SceneField)),
                        (SirenField, DemoWorkflowBuilders.FromInput(SirenField)),
                        (EscapeLightField, DemoWorkflowBuilders.FromInput(EscapeLightField)),
                        (CoverField, DemoWorkflowBuilders.FromInput(CoverField)),
                        ("Lock", DemoWorkflowBuilders.FromInput("Lock"))),
                }),
            DemoWorkflowBuilders.InputParams(
                (SceneField, SceneField), (SirenField, BooleanTarget), (EscapeLightField, BooleanTarget), (CoverField, NumberTarget), ("Lock", StringTarget)));

        Bind(seed, "Smoke emergency",
            "When smoke is detected, runs the visual emergency response: activates Away Mode, sounds the siren, " +
            "and (at night) lights the escape route, opens the cover and unlocks the door.",
            wEmergencyVisual,
            Binding(
                (SceneField, sceneIds[AwayModeScene].ToString()),
                (SirenField, PropertyBinding(D.Siren, SirenIsOn)),
                (EscapeLightField, PropertyBinding(D.CeilingLight, LightIsOn)),
                (CoverField, PropertyBinding(D.Blinds, CoverPosition)),
                ("Lock", PropertyBinding(D.Lock, LockState))),
            enabled: true,
            new[] { (StateChangeTrigger, StateChangeCfg(D.SmokeCo, "smokecodetector.smokeDetected", "true")) });

        var leakValve = DemoWorkflowBuilders.SetPropertyNode("n2", PropertyTargets.BooleanTerm, 360);
        var leakSiren = DemoWorkflowBuilders.SetPropertyNode("n3", PropertyTargets.BooleanTerm, 720);
        var leakScene = DemoWorkflowBuilders.ActivateSceneNode("n1", 1080);
        var leakNotify = DemoWorkflowBuilders.NotifyNode("n4", "Water leak",
            "Water leak detected: Away Mode is on, the water main is shut and the siren is sounding.", "error", 1440);
        var wLeakResponse = CreateWorkflow(seed, "Emergency response (water leak)",
            "An emergency response for a water leak: it shuts the water-main valve and sounds the siren first, so a " +
            "scene that cannot be delivered never keeps the water running, then activates the scene and sends a " +
            "notification. Scene, valve and siren flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { leakScene, leakValve, leakSiren, leakNotify },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))),
                    DemoWorkflowBuilders.Edge(B, "n2",
                        (TargetField, DemoWorkflowBuilders.FromInput(ValveField)),
                        (ValueField, DemoWorkflowBuilders.Literal(false))),
                    DemoWorkflowBuilders.Edge(B, "n3",
                        (TargetField, DemoWorkflowBuilders.FromInput(SirenField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge("n2", "n3"),
                    DemoWorkflowBuilders.Edge("n3", "n1"),
                    DemoWorkflowBuilders.Edge("n1", "n4"),
                }),
            DemoWorkflowBuilders.InputParams((SceneField, SceneField), (ValveField, BooleanTarget), (SirenField, BooleanTarget)));

        Bind(seed, "Water leak protection",
            "When a leak is detected in the kitchen or bathroom, runs the emergency response: shuts the water-main " +
            "valve, sounds the siren, activates Away Mode and notifies the household.",
            wLeakResponse,
            Binding(
                (SceneField, sceneIds[AwayModeScene].ToString()),
                (ValveField, PropertyBinding(D.WaterMainValve, "valve.isOpen")),
                (SirenField, PropertyBinding(D.Siren, SirenIsOn))),
            enabled: true,
            new[]
            {
                (StateChangeTrigger, StateChangeCfg(D.KitchenLeak, "sensor.leakDetected", "true")),
                (StateChangeTrigger, StateChangeCfg(D.BathroomLeak, "sensor.leakDetected", "true")),
            });

        var swRead = DemoWorkflowBuilders.GetPropertyNode("read", PropertyTargets.NumberTerm, 360);
        var swIfn = DemoWorkflowBuilders.IfElseNode("ifn",
            "expr: ${previous.read.Value} < ${parameter.MoistureBelow}",
            passthrough: [ValveField, DurationMsField],
            then: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.SetPropertyNode("t_open", PropertyTargets.BooleanTerm, 360),
                    DemoWorkflowBuilders.WaitNode(WaitNodeId, 0, passthrough: [ValveField], 720),
                    DemoWorkflowBuilders.SetPropertyNode("t_close", PropertyTargets.BooleanTerm, 1080),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, "t_open",
                        (TargetField, DemoWorkflowBuilders.FromInput(ValveField)),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, WaitNodeId,
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DurationMsField)),
                        (ValveField, DemoWorkflowBuilders.FromInput(ValveField))),
                    DemoWorkflowBuilders.Edge("t_open", WaitNodeId),
                    DemoWorkflowBuilders.Edge(WaitNodeId, "t_close",
                        (TargetField, DemoWorkflowBuilders.FromOutput(ValveField)),
                        (ValueField, DemoWorkflowBuilders.Literal(false))),
                }),
            els: null,
            720);
        var wSmartWatering = CreateWorkflow(seed, "Smart watering",
            "When the soil moisture reads below a threshold, opens an irrigation valve, waits, then closes it. " +
            "Soil sensor, the moisture-below threshold, the valve and the watering duration flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { swRead, swIfn },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "read", (TargetField, DemoWorkflowBuilders.FromInput("SoilSensor"))),
                    DemoWorkflowBuilders.Edge(B, "ifn",
                        (ValveField, DemoWorkflowBuilders.FromInput(ValveField)),
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DurationMsField))),
                    DemoWorkflowBuilders.Edge("read", "ifn"),
                }),
            DemoWorkflowBuilders.InputParams(
                ("SoilSensor", NumberTarget), ("MoistureBelow", NumberType), (ValveField, BooleanTarget), (DurationMsField, "Int")));

        Bind(seed, "Smart garden watering",
            "Every morning at 06:00, if the garden soil reads below 35% moisture, opens the irrigation valve " +
            "for ten minutes, then closes it.",
            wSmartWatering,
            Binding(
                ("SoilSensor", PropertyBinding(D.SoilProbe, "sensor.soilMoisture")),
                ("MoistureBelow", 35),
                (ValveField, PropertyBinding(D.IrrigationValve, "valve.isOpen")),
                (DurationMsField, 600000)),
            enabled: true,
            new (string, string?)[] { ("Cron", Cfg(new { cronExpression = "0 6 * * *" })) });

        var alWait = DemoWorkflowBuilders.WaitNode("w", 0, passthrough: ["Lock"], 360);
        var alLock = DemoWorkflowBuilders.SetPropertyNode("lk", PropertyTargets.StringTerm, 720);
        var wAutoLock = CreateWorkflow(seed, "Auto-lock",
            "Waits a configurable delay, then locks the door. The lock and the delay flow in as inputs — the " +
            "lock is forwarded THROUGH the Wait node so it's lockable after the wait completes.",
            DemoWorkflowBuilders.Definition(
                new[] { alWait, alLock },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "w",
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DelayMsField)),
                        ("Lock", DemoWorkflowBuilders.FromInput("Lock"))),
                    DemoWorkflowBuilders.Edge("w", "lk",
                        (TargetField, DemoWorkflowBuilders.FromOutput("Lock")),
                        (ValueField, DemoWorkflowBuilders.Literal("locked"))),
                }),
            DemoWorkflowBuilders.InputParams(("Lock", StringTarget), (DelayMsField, "Int")));

        Bind(seed, "Auto-lock front door",
            "When the front door closes, waits two minutes, then locks it automatically.",
            wAutoLock,
            Binding(
                ("Lock", PropertyBinding(D.Lock, LockState)),
                (DelayMsField, 120000)),
            enabled: true,
            new (string, string?)[] { (StateChangeTrigger, StateChangeCfg(D.DoorContact, "sensor.contactOpen", "false")) });

        var otlWait = DemoWorkflowBuilders.WaitNode("w", 0, passthrough: [OpeningField], 360);
        var otlReread = DemoWorkflowBuilders.GetPropertyNode("reread", PropertyTargets.NumberTerm, 720);
        var otlIfn = DemoWorkflowBuilders.IfElseNode("ifn",
            "expr: ${previous.reread.Value} > 0",
            passthrough: [TitleField, MessageField],
            then: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.NotifyNode(NotifyNodeId, string.Empty, string.Empty, "warning", 360),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, NotifyNodeId,
                        (TitleField, DemoWorkflowBuilders.FromInput(TitleField)),
                        (MessageField, DemoWorkflowBuilders.FromInput(MessageField))),
                }),
            els: null,
            1080);
        var wOpenTooLong = CreateWorkflow(seed, "Open-too-long alert",
            "Waits a configurable delay, re-reads a cover's position, and if it's still open sends a warning " +
            "notification. The opening, the delay, the title and the message flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { otlWait, otlReread, otlIfn },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "w",
                        (DurationMsField, DemoWorkflowBuilders.FromInput(DelayMsField)),
                        (OpeningField, DemoWorkflowBuilders.FromInput(OpeningField))),
                    DemoWorkflowBuilders.Edge("w", "reread", (TargetField, DemoWorkflowBuilders.FromOutput(OpeningField))),
                    DemoWorkflowBuilders.Edge(B, "ifn",
                        (TitleField, DemoWorkflowBuilders.FromInput(TitleField)),
                        (MessageField, DemoWorkflowBuilders.FromInput(MessageField))),
                    DemoWorkflowBuilders.Edge("reread", "ifn"),
                }),
            DemoWorkflowBuilders.InputParams(
                (OpeningField, NumberTarget), (DelayMsField, "Int"), (TitleField, StringType), (MessageField, StringType)));

        Bind(seed, "Garage left open → alert",
            "When the garage door opens, waits ten minutes and — if it's still open — sends a warning notification.",
            wOpenTooLong,
            Binding(
                (OpeningField, PropertyBinding(D.GarageDoor, CoverPosition)),
                (DelayMsField, 600000),
                (TitleField, "Garage open"),
                (MessageField, "The garage has been open for a while.")),
            enabled: true,
            new (string, string?)[] { (StateChangeTrigger, StateChangeCfg(D.GarageDoor, "cover.state", "open")) });

        var welcomeIfn = DemoWorkflowBuilders.IfElseNode("ifn",
            "expr: ${now.localHour} < 12",
            passthrough: [MorningSceneField, EveningSceneField],
            then: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.ActivateSceneNode("m_scene", 360),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, "m_scene", (SceneField, DemoWorkflowBuilders.FromInput(MorningSceneField))),
                }),
            els: (
                new List<object>
                {
                    DemoWorkflowBuilders.SubCanvasInputNode(),
                    DemoWorkflowBuilders.ActivateSceneNode("e_scene", 360),
                },
                new List<object>
                {
                    DemoWorkflowBuilders.Edge(B, "e_scene", (SceneField, DemoWorkflowBuilders.FromInput(EveningSceneField))),
                }),
            360);
        var wWelcome = CreateWorkflow(seed, "Welcome (time-aware)",
            "Picks a scene by time of day: before noon it activates the morning scene, otherwise the evening " +
            "scene. Both scenes flow in as inputs — a single IfElse on the local hour.",
            DemoWorkflowBuilders.Definition(
                new[] { welcomeIfn },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "ifn",
                        (MorningSceneField, DemoWorkflowBuilders.FromInput(MorningSceneField)),
                        (EveningSceneField, DemoWorkflowBuilders.FromInput(EveningSceneField))),
                }),
            DemoWorkflowBuilders.InputParams((MorningSceneField, SceneField), (EveningSceneField, SceneField)));

        var sub1 = DemoWorkflowBuilders.SubWorkflowNode("sub1", wSetCover, 360);
        var sub2 = DemoWorkflowBuilders.SubWorkflowNode("sub2", wSetCover, 720);
        var sub3 = DemoWorkflowBuilders.SubWorkflowNode("sub3", wSetSwitch, 1080);
        var sub4 = DemoWorkflowBuilders.SubWorkflowNode("sub4", wSendAlert, 1440);
        var wEveningRoutine = CreateWorkflow(seed, "Evening routine",
            "Composes the atom library via SubWorkflow nodes: closes the blinds and the curtains (Set a cover), turns " +
            "the outdoor light on (Set a switch), then sends a notification (Send an alert). Blinds, curtains and the outdoor light flow " +
            "in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { sub1, sub2, sub3, sub4 },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "sub1",
                        (CoverField, DemoWorkflowBuilders.FromInput(BlindsField)),
                        (PositionField, DemoWorkflowBuilders.Literal(0))),
                    DemoWorkflowBuilders.Edge(B, "sub2",
                        (CoverField, DemoWorkflowBuilders.FromInput(CurtainsField)),
                        (PositionField, DemoWorkflowBuilders.Literal(0))),
                    DemoWorkflowBuilders.Edge(B, "sub3",
                        ("Device", DemoWorkflowBuilders.FromInput(OutdoorLightField)),
                        ("On", DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge(B, "sub4",
                        (TitleField, DemoWorkflowBuilders.Literal("Evening routine")),
                        (MessageField, DemoWorkflowBuilders.Literal("Blinds and curtains closed, the outdoor light is on.")),
                        (LevelField, DemoWorkflowBuilders.Literal("info"))),
                    DemoWorkflowBuilders.Edge("sub1", "sub2"),
                    DemoWorkflowBuilders.Edge("sub2", "sub3"),
                    DemoWorkflowBuilders.Edge("sub3", "sub4"),
                }),
            DemoWorkflowBuilders.InputParams(
                (BlindsField, NumberTarget), (CurtainsField, NumberTarget), (OutdoorLightField, BooleanTarget)));

        var rscSub = DemoWorkflowBuilders.SubWorkflowNode("sub", wRunScene, 360);
        var rscInc = DemoWorkflowBuilders.NodeDict("inc", "IncrementHelper",
            configuration: new Dictionary<string, object?> { ["Delta"] = 1 }, x: 720);
        var rscNotify = DemoWorkflowBuilders.NotifyNode(NotifyBlock, "Party mode", "Party started!", "info", 1080);
        var wRunSceneCount = CreateWorkflow(seed, "Run scene & count",
            "Runs a scene (via the Run a scene atom), increments a counter helper, then notifies. The scene and the " +
            "counter helper flow in as inputs — a SubWorkflow composition plus a helper bump.",
            DemoWorkflowBuilders.Definition(
                new[] { rscSub, rscInc, rscNotify },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "sub", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))),
                    DemoWorkflowBuilders.Edge(B, "inc", ("HelperId", DemoWorkflowBuilders.FromInput("CounterHelper"))),
                    DemoWorkflowBuilders.Edge("sub", "inc"),
                    DemoWorkflowBuilders.Edge("inc", NotifyBlock),
                }),
            DemoWorkflowBuilders.InputParams((SceneField, SceneField), ("CounterHelper", StringType)));

        var mrN1 = DemoWorkflowBuilders.SetPropertyNode("n1", PropertyTargets.NumberTerm, 360);
        var mrN2 = DemoWorkflowBuilders.SetPropertyNode("n2", PropertyTargets.NumberTerm, 720);
        var mrN3 = DemoWorkflowBuilders.SetPropertyNode("n3", PropertyTargets.BooleanTerm, 1080);
        var wMorningRoutine = CreateWorkflow(seed, "Morning routine",
            "Opens the blinds and the curtains fully and turns the outdoor light off — the morning counterpart " +
            "of the evening routine. Blinds, curtains and the outdoor light flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { mrN1, mrN2, mrN3 },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1",
                        (TargetField, DemoWorkflowBuilders.FromInput(BlindsField)),
                        (ValueField, DemoWorkflowBuilders.Literal(100))),
                    DemoWorkflowBuilders.Edge(B, "n2",
                        (TargetField, DemoWorkflowBuilders.FromInput(CurtainsField)),
                        (ValueField, DemoWorkflowBuilders.Literal(100))),
                    DemoWorkflowBuilders.Edge(B, "n3",
                        (TargetField, DemoWorkflowBuilders.FromInput(OutdoorLightField)),
                        (ValueField, DemoWorkflowBuilders.Literal(false))),
                    DemoWorkflowBuilders.Edge("n1", "n2"),
                    DemoWorkflowBuilders.Edge("n2", "n3"),
                }),
            DemoWorkflowBuilders.InputParams(
                (BlindsField, NumberTarget), (CurtainsField, NumberTarget), (OutdoorLightField, BooleanTarget)));

        var wuN1 = DemoWorkflowBuilders.ActivateSceneNode("n1", 360);
        var wuN2 = DemoWorkflowBuilders.SetPropertyNode("n2", PropertyTargets.BooleanTerm, 720);
        var wuN3 = DemoWorkflowBuilders.NotifyNode("n3", "Good morning",
            "Good Morning is running and the coffee machine is on.", "info", 1080);
        var wWeekdayWakeup = CreateWorkflow(seed, "Weekday wake-up",
            "On weekday mornings, activates a scene, turns the coffee outlet on, then notifies. The scene and the " +
            "coffee outlet flow in as inputs.",
            DemoWorkflowBuilders.Definition(
                new[] { wuN1, wuN2, wuN3 },
                new[]
                {
                    DemoWorkflowBuilders.Edge(B, "n1", (SceneField, DemoWorkflowBuilders.FromInput(SceneField))),
                    DemoWorkflowBuilders.Edge(B, "n2",
                        (TargetField, DemoWorkflowBuilders.FromInput("CoffeeOutlet")),
                        (ValueField, DemoWorkflowBuilders.Literal(true))),
                    DemoWorkflowBuilders.Edge("n1", "n2"),
                    DemoWorkflowBuilders.Edge("n2", "n3"),
                }),
            DemoWorkflowBuilders.InputParams((SceneField, SceneField), ("CoffeeOutlet", BooleanTarget)));

        CreateWorkflow(seed, "IfElse returns value",
            "Demonstrates declared output ports: the IfElse checks whether a label is positive, returns " +
            "\"positive\" (Then) or \"not-positive\" (Else) through a declared Result port, and wires it " +
            "to the workflow output — so the execution-detail panel shows the returned value.",
            DemoWorkflowBuilders.IfElseReturnsValueDefinition(),
            DemoWorkflowBuilders.InputParams(("Label", NumberType)),
            DemoWorkflowBuilders.OutputParams(("Result", StringType)));

        Bind(seed, "Welcome home",
            "On arriving home, activates the right scene for the time of day (Good Morning before noon, otherwise Welcome Home).",
            wWelcome,
            Binding(
                (MorningSceneField, sceneIds[GoodMorningScene].ToString()),
                (EveningSceneField, sceneIds[WelcomeHomeScene].ToString())),
            enabled: true,
            new (string, string?)[] { ("GeofenceEnter", "{}") });

        Bind(seed, "Evening routine",
            "Fifteen minutes before sunset, closes the blinds and curtains, turns the outdoor light on, and notifies.",
            wEveningRoutine,
            Binding(
                (BlindsField, PropertyBinding(D.Blinds, CoverPosition)),
                (CurtainsField, PropertyBinding(D.Curtains, CoverPosition)),
                (OutdoorLightField, PropertyBinding(D.OutdoorLight, LightIsOn))),
            enabled: true,
            new (string, string?)[] { ("Sun", Cfg(new { @event = "Sunset", offsetMinutes = -15 })) });

        Bind(seed, "Remote 3 → Party",
            "Scene controller button 3 runs Party Mode and bumps the party counter.",
            wRunSceneCount,
            Binding(
                (SceneField, sceneIds[PartyModeScene].ToString()),
                ("CounterHelper", helperIds.GetValueOrDefault(PartyCounterHelper).ToString())),
            enabled: true,
            new[] { (DeviceEventTrigger, DeviceEventCfg(D.SceneController, SingleClickEvent, 2)) });

        Bind(seed, "Morning routine",
            "Thirty minutes after sunrise, opens the blinds and curtains and turns the outdoor light off.",
            wMorningRoutine,
            Binding(
                (BlindsField, PropertyBinding(D.Blinds, CoverPosition)),
                (CurtainsField, PropertyBinding(D.Curtains, CoverPosition)),
                (OutdoorLightField, PropertyBinding(D.OutdoorLight, LightIsOn))),
            enabled: true,
            new (string, string?)[] { ("Sun", Cfg(new { @event = "Sunrise", offsetMinutes = 30 })) });

        Bind(seed, "Weekday wake-up",
            "At 06:30 on weekdays, runs Good Morning and turns the coffee machine on.",
            wWeekdayWakeup,
            Binding(
                (SceneField, sceneIds[GoodMorningScene].ToString()),
                ("CoffeeOutlet", PropertyBinding(D.CoffeeOutlet, "outlet.channels[0].isOn"))),
            enabled: true,
            new (string, string?)[] { ("Cron", Cfg(new { cronExpression = "30 6 * * 1-5" })) });

        Bind(seed, "Low battery alert",
            "Sends a warning notification when any battery-powered device reports a low battery.",
            wSendAlert,
            Binding(
                (TitleField, "Low battery"),
                (MessageField, "A device reported a low battery."),
                (LevelField, "warning")),
            enabled: true,
            new (string, string?)[]
            {
                (StateChangeTrigger, StateChangeCfg(D.Lock, "lock.batteryLow", "true")),
                (StateChangeTrigger, StateChangeCfg(D.KitchenLeak, "sensor.batteryLow", "true")),
                (StateChangeTrigger, StateChangeCfg(D.SmokeCo, "smokecodetector.batteryLow", "true")),
                (StateChangeTrigger, StateChangeCfg(D.BedroomClimateSensor, "sensor.batteryLow", "true")),
            });

        await workflowDb.SaveChangesAsync(cancellationToken);

        foreach (var (workflow, def, inputParamsJson, outputParamsJson) in seed.PendingWorkflows)
        {
            ReeveWorkflow.Editor.WorkflowDefinitionAdmission.EnsureReadable(def, inputParamsJson, outputParamsJson);
            var admission = await workflowSecrets.AdmitAsync(
                new ReeveWorkflow.Core.Hosting.WorkflowSecretSave(owner, workflow.Id, ReeveWorkflow.Core.Hosting.WorkflowDefinitionOrigin.Edited),
                null, def, cancellationToken);
            admissions.Add((workflow.Id, admission));
            var version = new WorkflowVersion(Guid.NewGuid(), workflow.Id, 1, admission.Definition, inputParamsJson, outputParamsJson,
                owner, now, "Initial demo seed");
            workflowDb.WorkflowVersions.Add(version);
            workflow.SetDraftVersion(version, now);
            writtenWorkflows.Add(workflow.Id);
        }

        await workflowDb.SaveChangesAsync(cancellationToken);

        var pendingIds = seed.PendingAutomations.Select(item => item.Id).ToArray();
        var pendingNames = seed.PendingAutomations.Select(item => item.Name).ToArray();
        var candidates = await dbContext.Automations.AsNoTracking().Include(a => a.Triggers)
            .Where(a => pendingIds.Contains(a.Id) || pendingNames.Contains(a.Name)).ToListAsync(cancellationToken);
        var owned = DemoAutomationMatch.Owned(
            seed.PendingAutomations.Select(item => new DemoAutomationSeed(item.Id, item.Name, item.Description, item.WorkflowId)), candidates);
        var toCreate = seed.PendingAutomations
            .Where(item => !owned.ContainsKey(item.Id) && !seed.ExistingAutomationNames.Contains(item.Name)).ToList();

        var createdAutomationIds = new List<Guid>();
        var relational = dbContext.Database.IsRelational();
        var transaction = relational && dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using (transaction)
        {
            if (relational)
                await DeviceModelLock.TakeAsync(dbContext, cancellationToken);
            var workflowIds = toCreate.Select(item => item.WorkflowId).Distinct().ToArray();
            var workflowOwners = await workflowDb.Workflows.Where(workflow => workflowIds.Contains(workflow.Id))
                .ToDictionaryAsync(workflow => workflow.Id, workflow => workflow.CreatedByUserId, cancellationToken);
            foreach (var item in toCreate)
            {
                createdAutomationIds.Add(item.Id);
                dbContext.Automations.Add(new Automation(item.Id, item.Name, item.Description, item.WorkflowId, item.InputParametersJson, item.Enabled, false,
                    workflowOwners[item.WorkflowId], now));
                foreach (var (typeId, configJson) in item.Triggers)
                    dbContext.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), item.Id, typeId, configJson, true, now));
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            if (relational)
            {
                await AutomationHoldSettlement.SettleAsync(dbContext, businessEvents, createdAutomationIds, HoldSettling.PlaceOnly, now, cancellationToken);
                await NoteAlertsOfAsync(toCreate.Where(item => item.Triggers.Any(trigger => SunTriggerLocationAlert.IsSun(trigger.TypeId)))
                    .Select(item => item.Id).ToArray(), createdAutomationIds, cancellationToken);
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            }
        }

        automationRebuild = (seed, owned);
    }

    private async Task NoteAlertsOfAsync(IReadOnlyList<Guid> sunIds, IReadOnlyList<Guid> createdIds, CancellationToken cancellationToken)
    {
        if (sunIds.Count > 0)
        {
            businessEvents.Raise(dbContext, new SunTriggersChanged(sunIds));
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        await MissingReferenceNotes.NoteAsync(dbContext, workflowDb, businessEvents, HomeObjectKind.Automation, createdIds, now,
            cancellationToken);
    }

    private async Task RebuildBrokenDemoAutomationsAsync(AutomationSeedContext seed, IReadOnlyDictionary<Guid, Automation> owned,
        CancellationToken cancellationToken)
    {
        if (owned.Count == 0) return;
        var misses = await MissingReferenceReader.ForAutomationsAsync(dbContext, workflowDb, owned.Values.ToList(), cancellationToken);
        foreach (var item in seed.PendingAutomations)
        {
            if (!owned.TryGetValue(item.Id, out var automation) || automation.WorkflowId != item.WorkflowId) continue;
            if (!misses[automation.Id].Any(miss => miss.Kind is MissingReferenceKind.Device or MissingReferenceKind.Helper
                                                   && (miss.Location.StartsWith("trigger:", StringComparison.Ordinal)
                                                       || miss.Location.StartsWith("input:", StringComparison.Ordinal)))) continue;
            var request = new UpdateAutomationRequest(automation.Name, automation.Description, automation.WorkflowId, item.InputParametersJson,
                automation.FolderId, item.Triggers.Select(trigger => new UpdateAutomationTriggerItem(null, trigger.TypeId, trigger.ConfigJson)).ToList());
            try
            {
                await automations.UpdateAutomationAsync(automation.CreatedByUserId, automation.Id, request, cancellationToken);
            }
            catch (Exception exception) when (exception is ArgumentException or WorkflowNotFoundException or AutomationInputBindingRefusedException
                                                  or InvalidTriggerTypeException or AutomationFolderNotFoundException or AutomationNotFoundException)
            {
                logger.LogWarning("Demo automation '{Name}' still refers to a removed device and was not rebuilt: {Reason}", automation.Name, exception.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipping demo automation '{Name}' — a referenced device did not sync.")]
    private static partial void LogAutomationSkipped(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Demo content built for home {HomeId} ({DeviceCount} synced devices).")]
    private static partial void LogContentBuilt(ILogger logger, Guid homeId, int deviceCount);

    private sealed class AutomationSeedContext(HashSet<string> existingWorkflowNames, HashSet<string> existingAutomationNames)
    {
        public HashSet<string> ExistingWorkflowNames { get; } = existingWorkflowNames;
        public HashSet<string> ExistingAutomationNames { get; } = existingAutomationNames;

        public Dictionary<string, Guid> WorkflowIdsByName { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(Workflow Workflow, string Def, string InputParamsJson, string? OutputParamsJson)> PendingWorkflows { get; } = [];
        public List<(Guid Id, string Name, string Description, Guid WorkflowId, string InputParametersJson, bool Enabled, IReadOnlyList<(string TypeId, string ConfigJson)> Triggers)> PendingAutomations { get; } = [];
    }

    private Guid CreateWorkflow(AutomationSeedContext seed, string name, string description, string definitionJson, string inputParamsJson,
        string? outputParamsJson = null) =>
        CreateWorkflow(seed, Guid.NewGuid(), name, description, definitionJson, inputParamsJson, outputParamsJson);

    private Guid CreateWorkflow(AutomationSeedContext seed, Guid id, string name, string description, string definitionJson, string inputParamsJson,
        string? outputParamsJson = null)
    {
        if (seed.WorkflowIdsByName.TryGetValue(name, out var known))
        {
            return known;
        }

        if (seed.ExistingWorkflowNames.Contains(name))
        {
            var existingId = workflowDb.Workflows.Local.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase))?.Id
                ?? workflowDb.Workflows.AsNoTracking().First(w => w.Name == name).Id;
            seed.WorkflowIdsByName[name] = existingId;
            return existingId;
        }

        var wf = new Workflow(id, name, description, target.WorkflowOwnerUserId, now);
        workflowDb.Workflows.Add(wf);
        seed.PendingWorkflows.Add((wf, definitionJson, inputParamsJson, outputParamsJson));
        seed.ExistingWorkflowNames.Add(name);
        seed.WorkflowIdsByName[name] = id;
        return id;
    }

    private void Bind(AutomationSeedContext seed, string name, string description, Guid workflowId, string? inputParametersJson, bool enabled,
        IReadOnlyList<(string TypeId, string? ConfigJson)> triggers)
    {
        var id = DemoContentIds.Automation(name);
        if (seed.PendingAutomations.Any(item => item.Id == id)) return;
        if (inputParametersJson is null || triggers.Any(t => t.ConfigJson is null))
        {
            if (!seed.ExistingAutomationNames.Contains(name))
                LogAutomationSkipped(logger, name);
            return;
        }

        var resolved = triggers.Select(t => (t.TypeId, ConfigJson: t.ConfigJson!)).ToList();
        seed.PendingAutomations.Add((id, name, description, workflowId, inputParametersJson, enabled, resolved));
    }

    private static string? Binding(params (string Key, object? Value)[] entries)
    {
        if (entries.Any(e => e.Value is null))
        {
            return null;
        }

        return Cfg(entries.ToDictionary(e => e.Key, e => e.Value));
    }

    private object? PropertyBinding(string sourceId, string key) =>
        Resolve(sourceId) is { } id ? PropertyTargets.ToJson(new PropertyRef(id, key)) : null;

    private async Task CreateDashboardsAsync(
        IReadOnlyDictionary<string, Guid> rooms,
        IReadOnlyDictionary<string, Guid> helperIds,
        IReadOnlyDictionary<string, Guid> sceneIds,
        CancellationToken cancellationToken)
    {
        var existing = (await dbContext.SharedDashboards.Select(d => d.Name).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hasDefault = await dbContext.SharedDashboards.AnyAsync(d => d.IsDefault, cancellationToken);

        if (!existing.Contains("Home Overview"))
        {
            dbContext.SharedDashboards.Add(new SharedDashboard(
                DemoContentIds.HomeOverviewDashboard, "Home Overview", BuildHomeOverview(rooms, helperIds, sceneIds), isDefault: !hasDefault, now));
        }

        if (!existing.Contains("Climate & Energy"))
        {
            dbContext.SharedDashboards.Add(new SharedDashboard(
                DemoContentIds.ClimateEnergyDashboard, "Climate & Energy", BuildClimateEnergy(), isDefault: false, now));
        }

        if (!existing.Contains("Security"))
        {
            dbContext.SharedDashboards.Add(new SharedDashboard(
                DemoContentIds.SecurityDashboard, "Security", BuildSecurity(), isDefault: false, now));
        }

        var builders = new Dictionary<Guid, Func<string>>
        {
            [DemoContentIds.HomeOverviewDashboard] = () => BuildHomeOverview(rooms, helperIds, sceneIds),
            [DemoContentIds.ClimateEnergyDashboard] = () => BuildClimateEnergy(),
            [DemoContentIds.SecurityDashboard] = BuildSecurity,
        };
        var demoIds = builders.Keys.ToArray();
        var demo = await dbContext.SharedDashboards.Where(d => demoIds.Contains(d.Id)).ToListAsync(cancellationToken);
        var broken = await MissingReferenceReader.ForDashboardsAsync(dbContext, demo.Select(d => (d.Id, (string?)d.DefinitionJson)), cancellationToken);
        foreach (var dashboard in demo.Where(d => broken.Contains(d.Id)))
        {
            dashboard.Update(dashboard.Name, builders[dashboard.Id](), now);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        await MissingReferenceNotes.NoteAsync(dbContext, null, businessEvents, HomeObjectKind.Dashboard,
            [.. demo.Where(d => broken.Contains(d.Id)).Select(d => d.Id)], now, cancellationToken);
    }

    private string BuildHomeOverview(IReadOnlyDictionary<string, Guid> rooms, IReadOnlyDictionary<string, Guid> helperIds, IReadOnlyDictionary<string, Guid> sceneIds)
    {
        var leftTop = Leaf("rooms",
            rooms.Where(r => r.Key is "Living Room" or "Kitchen" or "Bedroom" or "Bathroom")
                 .Select(r => RoomWidget(r.Key, r.Value)).ToArray());
        var leftBottom = Leaf("scenes",
            SceneWidget(MovieNightScene, sceneIds[MovieNightScene]),
            SceneWidget(GoodMorningScene, sceneIds[GoodMorningScene]),
            SceneWidget(GoodNightScene, sceneIds[GoodNightScene]),
            SceneWidget(PartyModeScene, sceneIds[PartyModeScene]),
            HelperBoolWidget("Vacation mode", helperIds.GetValueOrDefault(VacationModeHelper)),
            HelperCounterWidget("Party counter", helperIds.GetValueOrDefault(PartyCounterHelper)));
        var rightTop = Leaf("ambient",
            WeatherWidget(), ClockWidget());
        var rightBottom = Leaf("security",
            DeviceWidget(D.Lock), DeviceWidget(D.GarageDoor), MapWidget(13, false, false, 0));

        return Dashboard(Columns([58, 42],
            Rows([52, 48], leftTop, leftBottom),
            Rows([40, 60], rightTop, rightBottom)));
    }

    private string BuildClimateEnergy()
    {
        var temps = Leaf("temps",
            TextWidget("Temperatures, humidity and power — live from your sensors."),
            ChartWidget(24, ("temperature", D.WeatherStation, "sensor.temperature", "#ef4444"), ("temperature", D.BedroomClimateSensor, "sensor.temperature", "#f59e0b")),
            DeviceWidget(D.Trv));
        var humidity = Leaf("humidity",
            ChartWidget(24, ("humidity", D.WeatherStation, "sensor.humidity", "#3b82f6")),
            DeviceWidget(D.Humidifier), DeviceWidget(D.Dehumidifier));
        var power = Leaf("power",
            ChartWidget(6, ("power", D.EnergyMeter, "sensor.power", "#10b981"), ("power", D.CoffeeOutlet, "outlet.power.power", "#8b5cf6")),
            DeviceWidget(D.WaterHeater));

        return Dashboard(Rows([34, 33, 33], temps, humidity, power));
    }

    private string BuildSecurity()
    {
        var left = Leaf("devices",
            DeviceWidget(D.AlarmPanel), DeviceWidget(D.Lock), DeviceWidget(D.DoorContact),
            DeviceWidget(D.GarageDoor), DeviceWidget(D.SmokeDetector), DeviceWidget(D.Siren));
        var right = Leaf("map-and-links",
            MapWidget(13, true, true, 24),
            LinkWidget("Automations", "/app/automations"));

        return Dashboard(Columns([55, 45], left, right));
    }

    private async Task SetFavoritesAsync(CancellationToken cancellationToken)
    {
        if (!target.ManageFavorites)
        {
            return;
        }

        var exists = await dbContext.UserPreferences.AnyAsync(p => p.UserId == target.OwnerUserId, cancellationToken);
        if (exists)
        {
            return;
        }

        var favorites = new[] { D.CeilingLight, D.FloorLamp, D.Tv, D.Trv, D.Lock, D.GarageDoor, D.CoffeeOutlet, D.WeatherStation }
            .Select(Resolve)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToArray();

        if (favorites.Length > 0)
        {
            dbContext.UserPreferences.Add(new Reeve.Domain.Entities.UserPreferences(target.OwnerUserId, favorites));
        }
    }

    private Guid? Resolve(string sourceId) => deviceIds.TryGetValue(sourceId, out var id) ? id : null;

    private static string Cfg(object o) => JsonSerializer.Serialize(o, JsonOptions);

    private string? StateChangeCfg(string deviceSourceId, string capabilityKey, string toValue) =>
        Resolve(deviceSourceId) is { } id ? Cfg(new { deviceId = id.ToString(), canonicalCapabilityKey = capabilityKey, toValue }) : null;

    private static string Toggle(bool v) => JsonSerializer.Serialize(new { kind = (int)CapabilityKind.Toggle, boolValue = v }, JsonOptions);
    private static string Num(double v) => JsonSerializer.Serialize(new { kind = (int)CapabilityKind.Number, numberValue = v }, JsonOptions);
    private static string TokenJson(string token) => JsonSerializer.Serialize(new { kind = (int)CapabilityKind.Enum, tokenValue = token }, JsonOptions);
    private static string OpenEnumJson(string text) => JsonSerializer.Serialize(new { kind = (int)CapabilityKind.OpenEnum, textValue = text }, JsonOptions);
    private static string ColorJson(int r, int g, int b) => JsonSerializer.Serialize(new { kind = (int)CapabilityKind.Color, colorValue = new { red = r, green = g, blue = b, model = (int)ColorModel.Rgb } }, JsonOptions);

    private string? DeviceEventCfg(string sourceId, string eventType, int buttonIndex) =>
        Resolve(sourceId) is { } id ? Cfg(new { deviceId = id.ToString(), eventType, buttonIndex = buttonIndex.ToString(CultureInfo.InvariantCulture) }) : null;

    private static string HelperStateChangeCfg(Guid helperId, string toValue) =>
        JsonSerializer.Serialize(new { helperId = helperId.ToString(), toValue }, JsonOptions);

    private static string Dashboard(object rootContainer) =>
        JsonSerializer.Serialize(new { version = 1, rootContainer }, JsonOptions);

    private static object Columns(int[] sizes, params object[] children) => new { id = $"col-{Guid.NewGuid():N}", layout = "columns", sizes, children, widgets = Array.Empty<object>() };
    private static object Rows(int[] sizes, params object[] children) => new { id = $"row-{Guid.NewGuid():N}", layout = "rows", sizes, children, widgets = Array.Empty<object>() };
    private static object Leaf(string id, params object[] widgets) => new { id, layout = "leaf", sizes = Array.Empty<int>(), children = Array.Empty<object>(), widgets };

    private static object RoomWidget(string name, Guid roomId) => new { id = $"room-{roomId:N}", type = "room", label = name, roomId = roomId.ToString() };
    private static object SceneWidget(string name, Guid sceneId) => new { id = $"scene-{sceneId:N}", type = "scene", label = name, sceneId = sceneId.ToString() };
    private object DeviceWidget(string sourceId) => new { id = $"dev-{sourceId}", type = "device", label = (string?)null, deviceId = Resolve(sourceId)?.ToString(), hiddenCapabilities = Array.Empty<string>() };
    private static object HelperBoolWidget(string label, Guid id) => new { id = $"hb-{id:N}", type = "helperBoolean", label, helperId = id.ToString() };
    private static object HelperCounterWidget(string label, Guid id) => new { id = $"hc-{id:N}", type = "helperCounter", label, helperId = id.ToString() };
    private static object WeatherWidget() => new { id = "weather", type = "weather", label = "Weather", latitude = 52.2297, longitude = 21.0122, units = "metric" };
    private static object ClockWidget() => new { id = "clock", type = "clock", label = "Clock", format = "digital", timezone = (string?)null };
    private static object MapWidget(int zoom, bool showLocations, bool showGeofences, int historyHours) => new { id = $"map-{zoom}-{historyHours}", type = "map", label = "Home", centerLat = 52.2297, centerLng = 21.0122, zoom, showLocations, showGeofences, historyHours };
    private static object TextWidget(string content) => new { id = $"text-{Guid.NewGuid():N}", type = "text", label = (string?)null, content, fontSize = "small", fontStyle = "normal" };
    private static object LinkWidget(string label, string href) => new { id = $"link-{Guid.NewGuid():N}", type = "link", label, href, external = false };

    private object ChartWidget(int timeRangeHours, params (string Label, string SourceId, string Metric, string Color)[] series) => new
    {
        id = $"chart-{Guid.NewGuid():N}",
        type = "historicalChart",
        label = (string?)null,
        timeRangeHours,
        series = series
            .Where(s => Resolve(s.SourceId).HasValue)
            .Select(s => new { id = $"s-{s.SourceId}-{s.Metric}", deviceId = Resolve(s.SourceId)!.Value.ToString(), metricName = s.Metric, color = s.Color })
            .ToArray(),
    };
}
