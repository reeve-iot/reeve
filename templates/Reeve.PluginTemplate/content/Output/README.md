# MyPlugin (Output)

Generated from `dotnet new reeve-plugin --kind=Output`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet build
dotnet test ./tests
```

Implement `MyPlugin.cs` to forward commands from the host (workflows, automations, scenes) to the device or service. Use `hostServices.AuditSink` to record actions the operator should see.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for the full 15-minute path. Plugins are trusted in-process code, not sandboxed.
