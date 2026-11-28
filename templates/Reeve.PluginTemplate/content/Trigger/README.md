# MyPlugin (Trigger)

Generated from `dotnet new reeve-plugin --kind=Trigger`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `ReeveWorkflow.Abstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet build
dotnet test ./tests
```

Triggers fire automations when the plugin decides a condition is met (a timer, an external event). Replace the polling loop in `MyPlugin.cs` with the real source. The host calls `StartAsync` with a `TriggerContext`, and you call `FireAsync()` on it whenever the trigger should fire.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for the full 15-minute path. Plugins are trusted in-process code, not sandboxed.
