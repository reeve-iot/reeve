using Microsoft.AspNetCore.Http;

namespace Reeve.PluginAbstractions;

/// <summary>The host's builder for an instance's routes, handed to <see cref="IPluginRoutes.MapRoutes"/>. Each call
/// describes one route; the host builds the endpoint itself.</summary>
public interface IPluginRouteBuilder
{
    /// <summary>Describe one route of this instance.</summary>
    /// <param name="pattern">An ASP.NET route pattern relative to <c>api/plugin/{instanceId}</c>, such as
    /// <c>state</c>, <c>things/{id:int}</c> or <c>files/{**path}</c>; an empty pattern is the prefix itself. The host
    /// refuses a pattern that does not parse, that is rooted (starts with <c>/</c> or <c>~/</c>), that has a <c>.</c> or
    /// <c>..</c> segment, or whose constraint the host cannot resolve.</param>
    /// <param name="httpMethods">The HTTP methods the route answers, at least one; each must be an HTTP token.</param>
    /// <param name="handler">The handler. It reads its input from the <see cref="HttpContext"/> itself (route values
    /// from <c>HttpRequest.RouteValues</c>, a JSON body through <c>ReadFromJsonAsync</c>) and writes the response.
    /// The handler's <see cref="HttpContext"/> is its own: its <c>RequestServices</c> never change and resolve no host
    /// service, also in callbacks the handler registers. They answer what the ASP.NET Core helpers a handler calls need
    /// (<c>WriteAsJsonAsync</c>, <c>ReadFromJsonAsync</c>, <c>IResult.ExecuteAsync</c>) and null for every other type,
    /// so authentication results such as <c>Results.Forbid</c> throw. See <see cref="IPluginRoutes"/> for the parts of
    /// the context a handler may rely on.</param>
    /// <param name="options">Who may call the route. <c>null</c> requires an authenticated caller with an access token.</param>
    /// <exception cref="InvalidOperationException">Thrown when called after <see cref="IPluginRoutes.MapRoutes"/> has
    /// returned.</exception>
    void Map(string pattern, IReadOnlyCollection<string> httpMethods, RequestDelegate handler, PluginRouteOptions? options = null);
}
