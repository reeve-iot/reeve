namespace Reeve.Infrastructure.Alerts.Following;

internal enum HomeObjectKind
{
    Device,
    Helper,
    Scene,
    Workflow,
    Geofence,
    Automation,
    Dashboard,
}

internal sealed record MissingReferencesChanged(HomeObjectKind Kind, IReadOnlyList<Guid> Ids);

internal sealed record ObjectRemoved(HomeObjectKind Kind, IReadOnlyList<Guid> Ids);

internal sealed record ObjectRenamed(HomeObjectKind Kind, Guid Id);

internal sealed record HomeLocationChanged;

internal sealed record SunTriggersChanged(IReadOnlyList<Guid> AutomationIds);

internal sealed record PluginTypeChanged(string TypeId);

internal sealed record WorkflowFactsChanged(IReadOnlyList<Guid> WorkflowIds);

internal sealed record CollapseJobChanged(Guid JobId, string? LastError);
