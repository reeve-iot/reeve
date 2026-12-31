using System;

namespace Reeve.Contracts;

/// <summary>A stored reference whose target no longer exists: <c>Kind</c> is "device", "helper", "scene",
/// "workflow" or "geofence"; <c>Location</c> names where it sits ("action:&lt;id&gt;", "trigger:&lt;id&gt;", "input:&lt;parameter&gt;", "workflow:&lt;node&gt;", "widget:&lt;path&gt;").</summary>
public sealed record MissingReferenceResponse(string Location, string Kind, Guid TargetId)
{
    public Guid? CalledWorkflowId { get; init; }

    public string? CalledWorkflowName { get; init; }
}
