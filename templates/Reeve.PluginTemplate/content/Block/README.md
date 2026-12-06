# MyPlugin (Block)

Generated from `dotnet new reeve-plugin --kind=Block`.

## Building

This project consumes the Reeve SDK (`ReeveWorkflow.Abstractions`, `Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet tool restore
dotnet build
dotnet test ./tests
```

The first command restores the tools of the project. The project pins `Reeve.PluginDev` in `.config/dotnet-tools.json`, and every build runs `reeve-plugindev declare`, which writes what the backend reads from your code (`declared`) into the copy of `reeve-plugin.json` in the build output. The file in the project stays as you wrote it. A build without the restored tool fails and says so; `-p:ReeveDeclareOnBuild=false` skips the step.

Workflow blocks add custom logic nodes to the workflow editor. Declare `Inputs` and `Outputs` on the factory so the canvas can wire them, and implement `ExecuteAsync` to read the inputs, do the work and return the outputs.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for
the full 15-minute path. Plugins are trusted code that shares its process with the other plugins of its pool, not
sandboxed.
