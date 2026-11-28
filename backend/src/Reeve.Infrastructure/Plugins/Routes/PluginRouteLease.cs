using Microsoft.AspNetCore.Http;

namespace Reeve.Infrastructure.Plugins.Routes;

internal sealed class PluginRouteLease(RequestDelegate[] handlers)
{
    private RequestDelegate[]? _handlers = handlers;
    private int _vacatedStatus = StatusCodes.Status404NotFound;

    public RequestDelegate? Handler(int route) => Volatile.Read(ref _handlers)?[route];

    public int VacatedStatus => Volatile.Read(ref _vacatedStatus);

    public void Vacate(int status)
    {
        Volatile.Write(ref _vacatedStatus, status);
        Volatile.Write(ref _handlers, null);
    }
}
