using System;
using System.Collections.Generic;
using System.Linq;

namespace Reeve.Domain.Entities;

public sealed class Scene
{
    private readonly List<SceneDeviceAction> deviceActions = [];

    private Scene()
    {
    }

    public Scene(Guid id, string name, string? description, string? icon, string? color,
        bool isEnabled, Guid createdByUserId, DateTimeOffset createdAtUtc, bool bypassExecutorPermissions = false)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Scene id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        Description = NormalizeOptional(description);
        Icon = NormalizeOptional(icon);
        Color = NormalizeOptional(color);
        IsEnabled = isEnabled;
        BypassExecutorPermissions = bypassExecutorPermissions;
        CreatedByUserId = createdByUserId == Guid.Empty ? throw new ArgumentException("Creator user id is required.", nameof(createdByUserId)) : createdByUserId;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string? Description { get; private set; }

    public string? Icon { get; private set; }

    public string? Color { get; private set; }

    public bool IsEnabled { get; private set; }

    public bool BypassExecutorPermissions { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public DateTimeOffset? LastActivatedAtUtc { get; private set; }

    public IReadOnlyCollection<SceneDeviceAction> DeviceActions => deviceActions;

    public IReadOnlyList<SceneDeviceAction> OrderedDeviceActions =>
        [.. deviceActions.OrderBy(action => action.Position).ThenBy(action => action.Id)];

    public void Update(string name, string? description, string? icon, string? color, DateTimeOffset updatedAtUtc)
    {
        Name = NormalizeRequired(name, nameof(name));
        Description = NormalizeOptional(description);
        Icon = NormalizeOptional(icon);
        Color = NormalizeOptional(color);
        UpdatedAtUtc = updatedAtUtc;
    }

    public bool HasDetails(string name, string? description, string? icon, string? color, bool isEnabled,
        bool bypassExecutorPermissions) =>
        Name == NormalizeRequired(name, nameof(name))
        && Description == NormalizeOptional(description)
        && Icon == NormalizeOptional(icon)
        && Color == NormalizeOptional(color)
        && IsEnabled == isEnabled
        && BypassExecutorPermissions == bypassExecutorPermissions;

    public void SetEnabled(bool enabled, DateTimeOffset updatedAtUtc)
    {
        IsEnabled = enabled;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetBypassExecutorPermissions(bool bypassExecutorPermissions, DateTimeOffset updatedAtUtc)
    {
        BypassExecutorPermissions = bypassExecutorPermissions;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void MarkActivated(DateTimeOffset activatedAtUtc)
    {
        LastActivatedAtUtc = activatedAtUtc;
    }

    public void AddDeviceAction(SceneDeviceAction action)
    {
        if (action.SceneId != Id)
        {
            throw new ArgumentException("Action does not belong to this scene.", nameof(action));
        }
        action.Position = deviceActions.Count == 0 ? 0 : deviceActions.Max(existing => existing.Position) + 1;
        deviceActions.Add(action);
    }

    public void RemoveDeviceAction(Guid actionId)
    {
        deviceActions.RemoveAll(a => a.Id == actionId);
    }

    public void ArrangeDeviceActions(IReadOnlyList<SceneDeviceAction> ordered)
    {
        if (ordered.Any(action => action.SceneId != Id))
        {
            throw new ArgumentException("Action does not belong to this scene.", nameof(ordered));
        }
        deviceActions.Clear();
        for (var position = 0; position < ordered.Count; position++)
        {
            ordered[position].Position = position;
            deviceActions.Add(ordered[position]);
        }
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class SceneDeviceAction
{
    private SceneDeviceAction()
    {
    }

    public SceneDeviceAction(Guid id, Guid sceneId, Guid logicalDeviceId, string capabilityKey,
        string targetValueJson, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Action id is required.", nameof(id)) : id;
        SceneId = sceneId == Guid.Empty ? throw new ArgumentException("Scene id is required.", nameof(sceneId)) : sceneId;
        LogicalDeviceId = logicalDeviceId == Guid.Empty ? throw new ArgumentException("Logical device id is required.", nameof(logicalDeviceId)) : logicalDeviceId;
        CapabilityKey = NormalizeRequired(capabilityKey, nameof(capabilityKey));
        TargetValueJson = targetValueJson ?? throw new ArgumentNullException(nameof(targetValueJson));
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid SceneId { get; private set; }

    public Scene Scene { get; private set; } = null!;

    public Guid LogicalDeviceId { get; private set; }

    public string CapabilityKey { get; private set; } = null!;

    public string TargetValueJson { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public int Position { get; internal set; }

    public void Update(string capabilityKey, string targetValueJson)
    {
        CapabilityKey = NormalizeRequired(capabilityKey, nameof(capabilityKey));
        TargetValueJson = targetValueJson ?? throw new ArgumentNullException(nameof(targetValueJson));
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class SceneBridgeExposure
{
    private SceneBridgeExposure()
    {
    }

    public SceneBridgeExposure(Guid sceneId, bool isExposed)
    {
        SceneId = sceneId == Guid.Empty ? throw new ArgumentException("Scene id is required.", nameof(sceneId)) : sceneId;
        IsExposed = isExposed;
    }

    public Guid SceneId { get; private set; }

    public Scene Scene { get; private set; } = null!;

    public bool IsExposed { get; private set; }

    public void Update(bool isExposed)
    {
        IsExposed = isExposed;
    }
}
