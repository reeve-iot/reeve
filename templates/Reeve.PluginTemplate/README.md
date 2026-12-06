# Reeve plugin template

This directory backs `dotnet new reeve-plugin`. Install the template once, then create a project per variant:

```bash
dotnet new install ./templates/Reeve.PluginTemplate
dotnet new reeve-plugin --kind=Input        --name=AcmeInput        -o ./AcmeInput
dotnet new reeve-plugin --kind=Output       --name=AcmeOutput       -o ./AcmeOutput
dotnet new reeve-plugin --kind=Trigger      --name=AcmeTrigger      -o ./AcmeTrigger
dotnet new reeve-plugin --kind=Block        --name=AcmeBlock        -o ./AcmeBlock
dotnet new reeve-plugin --kind=Notification --name=AcmeNotification -o ./AcmeNotification
```

The variant option is `--kind` (alias `-k`). The `dotnet new` host reserves `--type`, so the template cannot use it.

Each variant generates:

- `MyPlugin.csproj`, which produces `Reeve.Plugins.<Name>.dll`. It targets `net11.0` and is compiled with runtime async.
  Add a framework to `TargetFrameworks` to publish a second build with `reeve-plugindev pack`.
- `MyPlugin.cs`, `MyPluginFactory.cs` and `MyPluginRegistration.cs`, with the primary interface for the variant.
- `.config/dotnet-tools.json`, which pins the `Reeve.PluginDev` tool.
- `reeve-plugin.json`, a manifest stub with `pluginTypeId` and the `capabilities[]` of the variant.
- `tests/MyPlugin.Tests.csproj`, an xUnit v3 smoke test that uses `Reeve.PluginAuthoring.TestKit` to load the DLL in the test
  process and exercise the factory and lifecycle. It does not use the host's load context; use
  `reeve-plugindev validate` and a development backend for that.
- `Properties/launchSettings.json`, a debugger configuration.
- `.github/workflows/build-and-publish.yml`, a sample workflow that packs the plugin with `reeve-plugindev pack` and, on
  a `v*` tag, pushes the result as an OCI artifact to `ghcr.io/<owner>/<repo>`.

## Building a generated project

The generated projects consume the Reeve SDK (`Reeve.PluginAbstractions` in every variant, plus
`ReeveWorkflow.Abstractions` for Trigger and Block, and `Reeve.PluginAuthoring.TestKit` for the tests) as ordinary
`PackageReference`s from nuget.org. No repository checkout, private feed or `nuget.config` is needed:

```bash
dotnet tool restore
dotnet build -c Release
dotnet test ./tests -c Release
```

The project pins the `Reeve.PluginDev` tool in `.config/dotnet-tools.json`. Every build runs `reeve-plugindev declare` on
the copy of `reeve-plugin.json` in the build output, which adds the `declared` section the backend reads from the plugin's
code; the manifest in the project is never written. `EnableDynamicLoading` is on so that the build output holds the
plugin's package assemblies, as the publish does. A build without the restored tool fails and says to run
`dotnet tool restore`. Pass `-p:ReeveDeclareOnBuild=false` to skip the step.

The pinned versions are the ones the host itself runs. The `Reeve.PluginAuthoring.TestKit` package is published to nuget.org from its own repository, [reeve-iot/reeve-testkit](https://github.com/reeve-iot/reeve-testkit).

## Packaging a release

A release is packed with `reeve-plugindev pack`, the `Reeve.PluginDev` dotnet tool, which is published on nuget.org and
pinned in `.config/dotnet-tools.json`. The generated workflow restores it and packs on a tag. By hand:

```bash
dotnet tool restore
dotnet tool run reeve-plugindev pack --project MyPlugin.csproj --out pack-out --version 1.0.0 \
    --key <ed25519-private-key.pem> --signed-by <label-of-your-trusted-key>
```

This writes `pack-out/reeve-plugin.json` and `pack-out/layer.tar` for `oras push`. The output declares `builds`, which
only the OCI channel accepts: a host refuses it on a GitHub or GitLab release, so publish it to a registry. `pack`
refuses to run without `--key` unless you pass `--unsigned` (the sample workflow passes it only when you set
`ALLOW_UNSIGNED=true`). The tool needs the .NET 11 and ASP.NET Core 11 runtimes, and the `sdk:11.0` image has both. See
the [CLI reference](../../docs/development/plugin-dev-cli.md#install).

## Next steps

[Your first plugin in 15 minutes](../../docs/development/plugin-contribution-kit.md) is the full tutorial.
