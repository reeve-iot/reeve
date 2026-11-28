using System;

namespace Reeve.Contracts;

/// <summary>A stored reference whose target no longer exists: <c>Kind</c> is "device" or "helper"; <c>Location</c> names
/// where it sits ("action:&lt;id&gt;", "trigger:&lt;id&gt;", "input:&lt;parameter&gt;", "workflow:&lt;node&gt;", "widget:&lt;path&gt;").</summary>
public sealed record MissingReferenceResponse(string Location, string Kind, Guid TargetId);
