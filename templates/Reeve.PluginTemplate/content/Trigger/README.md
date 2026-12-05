# MyPlugin (Trigger)

Generated from `dotnet new reeve-plugin --kind=Trigger`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `ReeveWorkflow.Abstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet tool restore
dotnet build
dotnet test ./tests
```

The first command restores the tools of the project. The project pins `Reeve.PluginDev` in `.config/dotnet-tools.json`, and every build runs `reeve-plugindev declare`, which writes what the backend reads from your code (`declared`) into the copy of `reeve-plugin.json` in the build output. The file in the project stays as you wrote it. A build without the restored tool fails and says so; `-p:ReeveDeclareOnBuild=false` skips the step.

Triggers fire automations when the plugin decides a condition is met (a timer, an external event). Replace the polling loop in `MyPlugin.cs` with the real source. The host calls `StartAsync` with a `TriggerContext`, and you call `FireAsync()` on it whenever the trigger should fire.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for
the full 15-minute path. Plugins are trusted code that shares its process with the other plugins of its pool, not
sandboxed.
