# Your first plugin in 15 minutes

This tutorial walks a plugin author from a fresh checkout to a plugin published as an OCI artifact that operators
can install through the marketplace UI. The kit has three parts:

1. **A project template.** `dotnet new reeve-plugin --kind=Input` generates the project, manifest, tests and IDE
   launch profiles with the right interfaces wired. The variant option is `--kind` because the `dotnet new` host
   reserves `--type` for `project | item | solution`.
2. **A reload loop.** `reeve-plugindev watch` rebuilds on file change and drives the host's existing reload endpoint,
   so the development loop matches the production reload path.
3. **Pre-flight validation.** `reeve-plugindev validate` runs it locally. Its pre-flight uses `MetadataLoadContext`,
   and its default mode then loads the plugin in the tool's own process to compare the manifest's `declared` section
   with the code; `--metadata-only` runs no plugin code. It catches a missing factory, a manifest mismatch, a version
   mismatch or a stale declaration before the build is installed. The host's reload judges its target the same way
   before it stops the running instance: a declaration that differs from the build, a manifest that is missing or a
   floor the SDK of this Reeve does not meet refuses the reload and the running instance keeps running.

The tutorial builds a plugin in .NET. For one in Rust, C or another compiled language start at [native
plugins](plugin-authoring.md#native-plugins); steps 1 to 3, the template and the reload loop, do not apply to it, and the
operator installs it the same way.

## Prerequisites

- The .NET 11 SDK. The SDK packages and the dev tool restore from nuget.org, so no feed configuration is needed.
- For step 3, a checkout of the [Reeve repository](https://github.com/reeve-iot/reeve) and the database the
  backend needs, because the reload loop runs the backend from source. Start only the database from `deploy/`:

  ```bash
  cd deploy
  cp .env.example .env
  ./scripts/bootstrap-secrets.sh
  docker compose up -d timescaledb
  ```

  The backend run from source reads `Password=reeve` from its `appsettings.json`, while the script writes a random
  database password to `deploy/secrets/postgres-password`. Pass it to the backend with the environment variable
  `Database__Password="$(cat deploy/secrets/postgres-password)"` (see
  [`Database:Password`](../operations/configuration.md)). Do not start the full Compose stack: its backend would run
  beside the one you start from source.
- A user with the `integrations.manage` permission, and a personal access token whose scope includes
  `integrations.manage` (see [authentication](../architecture/security/authentication.md)).

## Step 1 — Install the template (one-time)

```bash
dotnet new install Reeve.PluginTemplate::<sdk-version>
```

The template is the `Reeve.PluginTemplate` package, released from [the SDK repository](https://github.com/reeve-iot/reeve-sdk/tree/main/templates/Reeve.PluginTemplate)
on the SDK's version; use the SDK version you build against, 1.4.0 or later. Use one of
the variants `Input`, `Output`, `Block` and `Notification`. `Input`, `Output` and `Notification`
generate an `IPluginFactory` with the matching primary interface; `Block` generates an
`IWorkflowBlockFactory` with its registration. Each comes with a manifest stub
whose `capabilities[]` is already populated. Do not use the variant `Trigger` if the template offers it: Reeve takes no
trigger type from a plugin and refuses a plugin that declares nothing else
([a plugin starts automations through its devices](plugin-authoring.md#a-plugin-starts-automations-through-its-devices)).

## Step 2 — Scaffold the plugin

```bash
dotnet new reeve-plugin --kind=Input --name=MyWeatherInput --companyName=Acme
cd MyWeatherInput
dotnet tool restore
dotnet build
dotnet test tests/
```

The generated project pins `Reeve.PluginDev` in `.config/dotnet-tools.json`, and every build runs
`reeve-plugindev declare` on the copy of `reeve-plugin.json` in the build output. That copy gains the `declared`
section the backend reads from your code; the manifest in the project is not written. A build without the restored
tool fails and names `dotnet tool restore`.

The project builds `Reeve.Plugins.MyWeatherInput.dll`. The smoke test under `tests/` uses the `PluginHarness`
(from `Reeve.PluginAuthoring.TestKit`) to load your DLL in-process, in a load context of its own, and assert that
the factory's primary interface is reachable. The harness runs purely in memory, with no Docker and no network. The
commands below run from the `MyWeatherInput` folder.

## Step 3 — Hot-reload against a running backend

The generated project pins the dev tool in `.config/dotnet-tools.json`, at a version no older than the SDK the plugin
builds against, and the `dotnet tool restore` of Step 2 installed it. Run it through the project's tool manifest:

```bash
dotnet tool run reeve-plugindev --help
```

The commands below are written as `reeve-plugindev ...`; run each as `dotnet tool run reeve-plugindev ...` in the
project. To install the tool globally instead, see [the CLI reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md#install).

`watch` rebuilds your project and asks the backend to reload the instance from the DLL the backend itself
resolved, so the backend has to read your build output. Run it from source with its directory of development builds
pointing there. A build found there wins over an installed plugin of the same type. The directory must not contain the
directory that plugins are installed to. The build writes `reeve-plugin.json` with its `declared` section beside the DLL, and the backend finds
the plugin only through that manifest: a `Reeve.Plugins.*.dll` with no manifest beside it is not loaded (see
[the plugin reference](../reference/plugins.md)):

```bash
cd <reeve-checkout>
Plugins__PluginsDirectory=<absolute-path>/MyWeatherInput/bin/Debug/net11.0 \
    dotnet run --project backend/src/Reeve.Api
```

A plugin runs in a plugin pool, a process of its own that Reeve deploys through a workload provider and that
fetches the plugin's files from the backend. The backend run from source needs an address the pool's container reaches
and a pool image built from the same checkout; [getting started](getting-started.md#running-the-backend-from-source)
gives the settings. Deploy a pool in Extensions > Plugins > Pools, make it the default, and assign your plugin's type to
it on the same tab. The pool keeps running while the backend restarts and is connected again once it is back.

The backend listens on `http://localhost:5299`, also when it runs with the settings for a pool, which add the bridge
address beside loopback. Add an instance of the plugin in the web app and copy its id
from the address of its Diagnostics page (`/app/admin/plugins/<instance-id>/diagnostics`). Then, from the
`MyWeatherInput` folder, run the watch loop:

```bash
reeve-plugindev watch \
    --project . \
    --backend http://localhost:5299 \
    --instance <instance-id> \
    --auth-header "Bearer <personal-access-token>"
```

On every `.cs` save the tool runs `dotnet build` and, on success, POSTs to
`/api/plugins/instances/{id}/reload` — the same endpoint the admin UI's "Reload"
button uses. The reload first judges the target (the host's version floor, the manifest's
selection and the pool's verification of the build against its declaration), drains
any in-flight state (if your plugin implements `IPluginDrainable`), swaps the
assembly, and replays state into the new instance. The pool also saves drain
state when it stops gracefully; a pool process that crashes or is killed loses it.

If the reload refuses the candidate (manifest missing, declaration that differs from
the build, a build the pool cannot load, a floor above the host) the backend answers
409 with the refusal's reason, the existing instance keeps running and its occurrence carries the refusal's code.
The tool prints the answer verbatim.

## Step 4 — Validate locally without uploading

```bash
reeve-plugindev validate \
    --manifest ./bin/Debug/net11.0/reeve-plugin.json \
    --dll ./bin/Debug/net11.0/Reeve.Plugins.MyWeatherInput.dll
```

To learn how an install reads the manifest, validate the manifest `pack` wrote (the same `pack` Step 5 runs in CI),
which names `builds` and carries the `declared` section. Pack unsigned into a scratch directory, then validate the
manifest and the DLL of the build for your runtime (the project file is named after the plugin, the assembly is
`Reeve.Plugins.<name>`):

```bash
reeve-plugindev pack --project ./MyWeatherInput.csproj --unsigned --out ./reeve-plugin-pack
reeve-plugindev validate \
    --manifest ./reeve-plugin-pack/reeve-plugin.json \
    --dll ./reeve-plugin-pack/net11.0/Reeve.Plugins.MyWeatherInput.dll
```

The validator runs the manifest through the parser the backend's install uses, then the tool's
`MetadataLoadContext`-based pre-flight, so "passes locally" for that manifest means that the install reads it and that
the build matches it. The tool's reading of the section does not judge the parts as the install does: it passes an
alert subscriber name declared twice, a trigger type, which the install ignores, and a block with a port that is both an
input and an output
or a shape the workflow library refuses, which the install refuses. A built manifest, one that names `builds` or whose
`sha256` is not the placeholder `REPLACED_BY_CI`, without a `declared` section is refused as `declaration_missing`, as a
host refuses it. A manifest that still carries the placeholder and no `builds` is a source manifest, wherever it lies,
and that includes the copy the build writes beside the DLL, because `declare` leaves the placeholder as it is. For a
source manifest `validate` checks the manifest against the code and passes without the section, and the tool says on
standard error that the build or `pack` adds it: a pass for a source manifest does not imply that the release is
accepted. A source manifest's placeholder `sha256` (`REPLACED_BY_CI`) is replaced by the hash of `--dll` before the
parse. A `declared` section the install's reading of the manifest refuses is refused in both modes. By default the tool
also loads the plugin in its own process, describes it and compares the result with the section (`declaration_mismatch`,
`declaration_failed`); add `--metadata-only` to run no plugin code. A `Block` plugin, which has no
`IPluginFactory`, passes when it exports its registration.

## Step 5 — Publish to an OCI registry

The template ships a GitHub Actions workflow at `.github/workflows/build-and-publish.yml`. On a tag push (`v0.1.0`)
it builds, runs the TestKit harness, packs the plugin with `reeve-plugindev pack` (which hashes and signs each
framework build) and pushes the manifest and the layer to the repository's own registry with `oras push`, as
`ghcr.io/<owner>/<repo>:0.1.0`. Set the `REEVE_PLUGIN_SIGNING_KEY` secret and the `REEVE_PLUGIN_SIGNED_BY` variable,
or `ALLOW_UNSIGNED=true` for an unsigned release.

```bash
git tag v0.1.0
git push origin v0.1.0
```

The packed manifest declares `builds`, and a host accepts that only on the OCI channel. A GitHub release of the same
files is skipped at sync. Operators add your plugin as an OCI repository, the registry host and repository without a
tag (`ghcr.io/<owner>/<repo>`). `ghcr.io` is on the built-in host allowlist, so no `Repositories:AllowedHosts` entry is
needed for it. A GitHub package starts private: make it public, or give the operator a token that can read it. The
workflow downloads a pinned `oras` release and checks it against its published SHA-256 before using it.

## Related guides

- [TestKit reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md) — every public fake, helper, and the
  `PluginHarness` API.
- [Client-gated flows](client-value-flows.md) — gating an action flow on a client
  capability and asking the client for a secret value.
- [Flow end hook](flow-end-hook.md) — stopping work a flow started when the host
  ends the flow: abort, timeout, expiry.
- [Dev CLI reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md) — `reeve-plugindev` subcommand
  reference.
- [JSON source generation](json-source-generation.md) — generated JSON metadata for
  stored values and session-plane payloads, so a missing type fails the build.
- [Plugin reference](../reference/plugins.md) — plugin types, lifecycle, manifest schema, and the
  multi-step configuration flow for plugins that need OAuth, a pairing button or
  conditional fields.

## Trust model

A plugin is trusted code that shares a pool process with the other plugins of the pool. Its declared
permissions are consent and an audit trail, not containment: an operator installing it is
deciding to run your program on their server.

The contribution kit helps you build and test a plugin; it does not sandbox one. `PluginHarness` simulates host services for offline unit testing, and
the pre-flight validator catches honest mistakes — a missing required interface,
a target-framework mismatch, capability declaration drift — without running
plugin code.

There are no quality tiers and no certification programme; a manifest declaring
one is rejected. The only trust signal is a signature the operator's own trusted
key list verifies, computed server-side and impossible for an author to set. Sign
your releases and request the narrowest permission set your plugin needs. See
[plugin trust and publishers](../architecture/security/plugin-trust.md).
