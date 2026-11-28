namespace Reeve.PluginAbstractions;

/// <summary>Optional interface for a plugin instance that serves HTTP routes of its own. The host calls
/// <see cref="MapRoutes"/> once after every successful <c>StartAsync</c> of the instance, from the instance's own load
/// context, so a handler closes over the instance and reaches its state directly.</summary>
/// <remarks>
/// <para>Every route is served under <c>api/plugin/{instanceId}</c>, where the instance id is written in the hyphenated
/// GUID format: <c>routes.Map("state", ["GET"], handler)</c> answers <c>GET api/plugin/{instanceId}/state</c>. The host
/// builds each endpoint from what <see cref="IPluginRouteBuilder.Map"/> describes, with its own access rules, write
/// acknowledgement and routing metadata; a plugin adds no endpoint metadata of its own.</para>
/// <para>The host refuses the whole set when <see cref="MapRoutes"/> throws or when any route is refused (see
/// <see cref="IPluginRouteBuilder.Map"/>). The instance keeps running, and every path under its prefix answers 404.</para>
/// <para>Each start replaces the instance's previous set as a whole. While the instance runs, a path under its prefix
/// that the current set does not map answers 404, a method a route does not map included. An instance that has served
/// routes on this replica since the host started answers 503 on every path under its prefix while it is stopped or
/// being reloaded; one that has not answers 404. Once the instance is deleted, its prefix answers 404. A request routed
/// before a stop, a reload or a delete that reaches its endpoint after it gets the same answer, 503 or 404, and is not
/// handed to the replaced instance. Routes live on the replica that runs the instance and are not persisted.</para>
/// <para>The host awaits the acknowledgement of the request's writes when the handler starts the response, or when the
/// handler returns if it has not started it; a write made after the response started is not awaited. When the host
/// refuses or cannot confirm the write, it answers as on a host route. A handler that lets the refused commit's
/// exception propagate gets the host's error envelope with <c>503</c> and <c>Retry-After</c> (<c>write_refused</c>).
/// A handler that returns with a status below 400 gets that envelope, or <c>202</c> (<c>write_unconfirmed</c>), in
/// place of its status, headers and body when it wrote no body; when it wrote one, it keeps the body under
/// <c>503</c> with <c>Retry-After</c> or <c>202</c>. A status of 400 or above stays, and an unconfirmed write adds
/// the <c>Reeve-Replication: unconfirmed</c> header to it.</para>
/// <para>A handler may rely on the request (method, path, route values, query, headers and body), the response, the
/// caller's claims in <c>HttpContext.User</c> and <c>HttpContext.RequestAborted</c>. Connection details, request
/// features and items that host middleware sets are not part of the contract; <c>Items</c> starts empty, and
/// <c>HttpContext.RequestServices</c> resolves no host service, during the handler and in any callback it registers on
/// the response. A handler reaches the host through the instance's <see cref="IPluginHostServices"/>.</para>
/// </remarks>
public interface IPluginRoutes
{
    /// <summary>Describe this instance's routes on <paramref name="routes"/>, relative to the instance prefix. Return
    /// quickly: the host calls this while it starts the instance, and the builder accepts no routes after this returns.</summary>
    void MapRoutes(IPluginRouteBuilder routes);
}
