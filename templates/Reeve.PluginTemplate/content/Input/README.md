# MyPlugin (Input)

Generated from `dotnet new reeve-plugin --kind=Input`.

## Building

This project consumes the Reeve SDK (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring.TestKit`) as `PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet tool restore
dotnet build
dotnet test ./tests
```

The first command restores the tools of the project. The project pins `Reeve.PluginDev` in `.config/dotnet-tools.json`, and every build runs `reeve-plugindev declare`, which writes what the backend reads from your code (`declared`) into the copy of `reeve-plugin.json` in the build output. The file in the project stays as you wrote it. A build without the restored tool fails and says so; `-p:ReeveDeclareOnBuild=false` skips the step.

## 15-minute path

1. Open the project in your IDE. Replace the `acme-my-plugin` slug in `MyPluginFactory.cs` and `reeve-plugin.json` with your own.
2. Implement the integration in `MyPlugin.cs`. `StartAsync` connects, `SendDeviceCommandAsync` forwards commands to the device and `TriggerResyncAsync` repeats discovery.
3. Use `hostServices.DeviceEvents` to publish discovered devices and state changes, and `hostServices.IssueRegistry` to surface repair issues to the operator.
4. Run `dotnet test ./tests`. The smoke test loads your DLL with the TestKit harness in the test process and asserts that the factory is wired correctly. It does not use the host's load context; `reeve-plugindev validate` runs the host's pre-flight checks on a built DLL.
5. Hot-reload against a backend run from source:
   `reeve-plugindev watch --project . --backend http://localhost:5299 --instance <pluginInstanceId>
   --auth-header "Bearer <token>"` rebuilds on save and asks the backend to reload the instance. Run it as
   `dotnet tool run reeve-plugindev`: the tool is pinned in `.config/dotnet-tools.json`. The
   [contribution kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md) shows
   how a reload reaches your build.
6. Push a `v*` tag. The included workflow packs the plugin with `reeve-plugindev pack` and pushes it to the repository's container registry, where operators add it as an OCI repository.

## Layout

- `MyPlugin.csproj` is the plugin project. It produces `Reeve.Plugins.MyPlugin.dll`.
- `MyPlugin.cs`, `MyPluginFactory.cs` and `MyPluginRegistration.cs` are the integration surface.
- `reeve-plugin.json` is the manifest the host validates before it loads the plugin (`pluginTypeId`, `capabilities`, `minBackendVersion` and so on).
- `tests/` holds an xUnit v3 smoke test using `Reeve.PluginAuthoring.TestKit` (`PluginHarness`, `FakePluginHostServices`).
- `Properties/launchSettings.json` is a debugger configuration for VS Code, Rider and Visual Studio.
- `.github/workflows/build-and-publish.yml` is a sample GitHub Actions release workflow that packs the plugin and pushes it to the registry.

## Trust model

Plugins are trusted code that shares its process with the other plugins of its pool, not sandboxed. The backend judges a
reload's target (the version floor, the manifest's selection and the pool's verification of the build) before it stops
the running instance. A refused reload answers 409 with the refusal's reason, the instance keeps running and its
occurrence carries the refusal's code, but anything that passes runs with the full privileges of the pool process, a
child of the backend. See the [contribution
kit](https://github.com/reeve-iot/reeve/blob/main/docs/development/plugin-contribution-kit.md).
