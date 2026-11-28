# MyPlugin (Block)

Generated from `dotnet new reeve-plugin --kind=Block`.

## Building

This project consumes the Reeve SDK (`ReeveWorkflow.Abstractions`, `Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet build
dotnet test ./tests
```

Workflow blocks add custom logic nodes to the workflow editor. Declare `Inputs` and `Outputs` on the factory so the canvas can wire them, and implement `ExecuteAsync` to read the inputs, do the work and return the outputs.

See the [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) for the full 15-minute path. Plugins are trusted in-process code, not sandboxed.
