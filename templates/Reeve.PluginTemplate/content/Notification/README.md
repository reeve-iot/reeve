# MyPlugin (Notification)

Generated from `dotnet new reeve-plugin --kind=Notification`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet build
dotnet test ./tests
```

Notification plugins deliver user-visible messages (push, chat, email). Implement `SendNotificationAsync` for delivery and `TestNotificationAsync` for the "Test" button in the administration UI.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for the full 15-minute path. Plugins are trusted in-process code, not sandboxed.
