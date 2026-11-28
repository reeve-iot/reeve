using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Routes;

namespace Reeve.Tests.Shared;

public static class TestPluginInstanceRoutes
{
    public static PluginInstanceRoutes Create() =>
        new(new ServiceCollection().AddLogging().AddRouting().BuildServiceProvider(), [], NullLogger<PluginInstanceRoutes>.Instance);
}
