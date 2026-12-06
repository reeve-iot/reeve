# Hello World plugin

A minimal Reeve notification plugin. It shows the structure and lifecycle every native plugin has, without the
complexity of a real integration (MQTT, HTTP, databases).

The plugin implements `INotificationSink`. It writes each notification to the console and to the platform logger, and
reports itself healthy.

## Project structure

```
HelloWorldPlugin/
├── HelloWorldPlugin.csproj           # References only PluginAbstractions and Contracts
├── HelloWorldPlugin.cs               # The plugin
├── HelloWorldPluginFactory.cs        # Describes the plugin and creates instances
├── HelloWorldPluginRegistration.cs   # Entry point the plugin host finds
├── reeve-plugin.json                 # Manifest
└── README.md
```

## Building

From the repository root:

```bash
dotnet build examples/HelloWorldPlugin/HelloWorldPlugin.csproj -c Release
```

The output is `examples/HelloWorldPlugin/bin/Release/net11.0/HelloWorldPlugin.dll`.

This example references the SDK projects inside this repository, which is why it builds from a checkout. A plugin in
its own repository references the NuGet packages `Reeve.PluginAbstractions` and `Reeve.Contracts` from nuget.org
instead, and needs no extra feed configuration.

## Running a plugin

To run a plugin against a backend, start from the plugin template, which sets up the project, the manifest and a test,
and use the hot-reload loop. [Your first plugin in 15 minutes](../../docs/development/plugin-contribution-kit.md) walks
through it. The template produces the same structure as this example.

## Code walkthrough

### HelloWorldPlugin.cs

The plugin class implements `INotificationSink`:

```csharp
public sealed class HelloWorldPlugin : INotificationSink
{
    public HelloWorldPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config,
        IPluginHostServices hostServices) { ... }

    public Task StartAsync(CancellationToken cancellationToken) { ... }
    public Task StopAsync(CancellationToken cancellationToken) { ... }
    public PluginHealthReport GetHealth() { ... }

    public Task SendNotificationAsync(string title, string message, ...) { ... }
    public Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(...) { ... }

    public ValueTask DisposeAsync() { ... }
}
```

- `instanceId` identifies this instance, so several independent configurations of one plugin can run at once.
- `hostServices.Logger` is the platform logger. It respects the configured log level and writes structured logs.
- `config` holds the instance's configuration from the database. It is empty in this example. A real plugin would read
  API keys and URLs from it.

### HelloWorldPluginFactory.cs

The factory declares the plugin's metadata and creates instances:

```csharp
public sealed class HelloWorldPluginFactory : IPluginFactory
{
    public string PluginTypeId => "hello-world";
    public string DisplayName => "Hello World";
    public string Description => "...";
    public PluginCategory Category => PluginCategory.Output;   // Input, Output or InputOutput

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config,
        IPluginHostServices host) =>
        new HelloWorldPlugin(instanceId, config, host);
}
```

`PluginTypeId` is the unique id under which the type and its instances are stored.

### HelloWorldPluginRegistration.cs

The registration lists the factories the assembly provides. The plugin host finds this class by reflection:

```csharp
public sealed class HelloWorldPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new HelloWorldPluginFactory()
    ];
}
```

An assembly can export more than one factory.

### reeve-plugin.json

The manifest names the plugin type, its assembly and version, the capabilities it provides (`notification` here), the
permissions it asks the operator for (none here) and the lowest backend version it needs.

The manifest of this example has no `declared` section, the generated description of the plugin's code that a backend
reads in place of loading the assembly. A backend refuses a native plugin whose manifest has none, so the checked-in
manifest is not one a backend accepts. A manifest a backend accepts is produced by the plugin template's build, which
writes the section into the copy of the manifest in the build output, or by `reeve-plugindev declare --manifest <path>`
on a copy beside the built assembly.

## Dependency rules

A plugin references `Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`, `Reeve.Contracts` and ordinary NuGet
packages. It must never reference `Reeve.Application`, `Reeve.Infrastructure` or `Reeve.Domain`. Plugins are loaded
and wired only through the plugin host at runtime, which is what lets them be updated and distributed independently.
See [the architecture constraints](../../docs/architecture/constraints.md#the-plugin-reference-set).

## Extending it

To send notifications to an external service:

1. Declare configuration fields in the factory:

   ```csharp
   public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
   [
       new PluginConfigField("ApiKey", "API Key", PluginConfigFieldType.Password,
           Required: true, Sensitive: true, DefaultValue: null,
           Description: "Your service API key."),
   ];
   ```

2. Read the configuration and create a client through `IHttpEgress`. Declare the `http.outbound` permission and the
   hosts you call in the manifest, because plugin egress reaches only the hosts the operator's grant admits.

   ```csharp
   public async Task SendNotificationAsync(string title, string message, ...)
   {
       if (!config.TryGetValue("ApiKey", out var apiKey))
           return;

       var client = hostServices.TryGet<IHttpEgress>()!.CreateHttpClient();
       await client.PostAsJsonAsync("https://api.example.com/send", new { title, message }, cancellationToken);
   }
   ```

3. Test with a substitute host:

   ```csharp
   var host = Substitute.For<IPluginHostServices>();
   host.Logger.Returns(Substitute.For<ILogger>());
   var plugin = new HelloWorldPlugin(Guid.NewGuid(), config, host);
   await plugin.SendNotificationAsync("Test", "Message");
   ```

## Next steps

- [Plugin authoring guide](../../docs/development/plugin-authoring.md)
- [Plugin contribution kit](../../docs/development/plugin-contribution-kit.md)
- The official plugins live in separate repositories on GitHub. The Zigbee2MQTT and notification plugins are in
  [`reeve-common-plugins`](https://github.com/reeve-iot/reeve-common-plugins). The [architecture overview](../../docs/architecture/README.md) lists the rest.
