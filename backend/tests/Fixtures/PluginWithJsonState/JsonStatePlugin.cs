using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace PluginWithJsonState;

public sealed record StoredState(string Name, int Count, IReadOnlyList<string> Tags);

public enum StateMode
{
    Quiet,
    Loud,
}

public sealed class JsonStateRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new JsonStateFactory()];
}

/// <summary>Round-trips its own record through System.Text.Json's reflection path, which is how a plugin that
/// persists its state leaves its types in the framework's static member-accessor cache.</summary>
public sealed class JsonStateFactory : IPluginFactory
{
    public string PluginTypeId => "lazy-dependency";
    public string DisplayName => "Json State";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices) =>
        new JsonStatePlugin();
}

/// <summary>Serves its state over routes of its own whose handlers read its types from a JSON body and a route value,
/// and try to resolve a host service closed over its own type, so the host's routing, JSON and DI machinery see its
/// types.</summary>
public sealed class JsonStatePlugin : IReevePlugin, IPluginRoutes
{
    private StoredState? _state;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new StoredState("a", 1, ["x", "y"]));
        _state = JsonSerializer.Deserialize<StoredState>(json);
        return Task.CompletedTask;
    }

    public void MapRoutes(IPluginRouteBuilder routes)
    {
        routes.Map("state", ["GET"], context => context.Response.WriteAsJsonAsync(_state));
        routes.Map("state", ["POST"], async context =>
        {
            var body = await context.Request.ReadFromJsonAsync<StoredState>();
            await context.Response.WriteAsync(body!.Count.ToString(CultureInfo.InvariantCulture));
        });
        routes.Map("mode/{mode}", ["GET"], context =>
            context.Response.WriteAsync(Enum.Parse<StateMode>((string)context.Request.RouteValues["mode"]!).ToString()));
        routes.Map("services", ["GET"], context =>
        {
            string own;
            try
            {
                own = context.RequestServices.GetService(typeof(ILogger<JsonStatePlugin>)) is null ? "missing" : "resolved";
            }
            catch (InvalidOperationException)
            {
                own = "refused";
            }

            var host = context.RequestServices.GetService(typeof(ILoggerFactory)) is null ? "missing" : "host";
            return context.Response.WriteAsync($"{own} {host}");
        });
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => throw new NotSupportedException("Fixture only.");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
