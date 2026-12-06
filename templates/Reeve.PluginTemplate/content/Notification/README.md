# MyPlugin (Notification)

Generated from `dotnet new reeve-plugin --kind=Notification`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet tool restore
dotnet build
dotnet test ./tests
```

The first command restores the tools of the project. The project pins `Reeve.PluginDev` in `.config/dotnet-tools.json`, and every build runs `reeve-plugindev declare`, which writes what the backend reads from your code (`declared`) into the copy of `reeve-plugin.json` in the build output. The file in the project stays as you wrote it. A build without the restored tool fails and says so; `-p:ReeveDeclareOnBuild=false` skips the step.

Notification plugins deliver user-visible messages (push, chat, email). Implement `SendNotificationAsync` for delivery and `TestNotificationAsync` for the "Test" button in the administration UI.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for
the full 15-minute path. Plugins are trusted code that shares its process with the other plugins of its pool, not
sandboxed.
