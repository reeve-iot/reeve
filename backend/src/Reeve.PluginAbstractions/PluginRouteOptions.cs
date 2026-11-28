namespace Reeve.PluginAbstractions;

/// <summary>The access rules of one plugin route, which the host turns into the endpoint's authorization. The default
/// instance requires an authenticated caller with an access token, as a host route without a permission does.</summary>
public sealed record PluginRouteOptions
{
    /// <summary>Serve the route to any caller, signed in or not. Cannot be combined with
    /// <see cref="RequiredPermission"/>.</summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>A permission code the host guards its own routes with, such as <c>devices.control</c>: a code from the
    /// host's permission catalogue that has an authorization policy of the same name. The route then requires an access
    /// token that carries that permission, checked by that policy. A catalogue code the host checks only inside its own
    /// handlers, such as <c>rooms.view</c>, has no such policy; the host refuses the set when the instance starts and
    /// logs the code.</summary>
    public string? RequiredPermission { get; init; }
}
