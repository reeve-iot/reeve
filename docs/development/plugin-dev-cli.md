# reeve-plugindev: CLI reference

`reeve-plugindev` is a .NET tool for plugin authors. It rebuilds and reloads a plugin while you work, runs the
pre-flight checks locally, validates and renders a deployment manifest, replays adapter frames against an
observer, and packs a plugin for release. It is published on nuget.org as the `Reeve.PluginDev` dotnet tool, at the
same version as the SDK packages.

The tool is a thin wrapper around `dotnet build`, `dotnet test` and an HTTP client that drives the host's existing
reload endpoint. There is no separate hot-reload path: whatever `watch` triggers also happens when an operator clicks
"Reload" in the admin UI, so the development loop matches production.

## Install

```bash
dotnet tool install -g Reeve.PluginDev
reeve-plugindev --help
```

To pin the tool per repository, use a tool manifest. `dotnet tool restore` then installs it on any machine:

```bash
dotnet new tool-manifest
dotnet tool install Reeve.PluginDev --version <sdk-version>
dotnet tool run reeve-plugindev --help
```

Use the tool at the version of the SDK the plugin builds against, or newer. In CI, install it into a local directory:

```bash
dotnet tool install Reeve.PluginDev --version <sdk-version> --tool-path "$PWD/.reeve-tools"
export PATH="$PWD/.reeve-tools:$PATH"
```

The tool runs on the .NET 11 runtime and the ASP.NET Core 11 runtime, because it loads the host's own plugin loader,
which references `Microsoft.AspNetCore.App`. The `mcr.microsoft.com/dotnet/sdk:11.0` image has both, and a
runtime-only `dotnet/runtime` image does not. The tool does not roll forward to a newer major version. What `pack`
strips and checks is judged against the shared framework of the runtime the host runs, and a tool executing on
another major would judge a different one.

## Subcommands

### `watch`: rebuild on change, drive reload

```bash
reeve-plugindev watch \
    --project <path-to-plugin-csproj-folder> \
    --backend http://localhost:5299 \
    --instance <instance-guid> \
    [--debounce-ms 250] \
    [--auth-header "Bearer <token>"]
```

- A debounced file watcher observes `*.cs` and `*.csproj`, excluding `bin/` and `obj/`.
- On each batch, `watch` runs `dotnet build <project>` and waits for it.
- After a successful build it POSTs to `<backend>/api/plugins/instances/<instance>/reload`, the same endpoint the
  admin interface calls.
- It prints the response body, so a reload the host refuses before it stops the running instance (a manifest that is
  missing, a declaration that differs from the build, a build the pool cannot load, a version floor above the host
  under `Enforce`) answers 409 and shows its reason in the terminal. The instance keeps running and its occurrence
  carries the refusal's code.

### `validate`: run pre-flight on a manifest + DLL pair locally

```bash
reeve-plugindev validate \
    --manifest <path-to-reeve-plugin.json> \
    --dll <path-to-plugin.dll> \
    [--sdk-version <version>] [--metadata-only]
```

- `--sdk-version` defaults to the version of the `Reeve.PluginAbstractions` the tool was built with, so a manifest whose
  `minBackendVersion` is that version or lower passes the version check. `minBackendVersion` is the SDK version a
  build needs, and the tool compares it with the SDK it carries, never with a backend.
- A manifest over 1 MiB is rejected first, in both modes, with `manifest_too_large` and exit code 3, the cap the
  install applies.
- It runs the manifest through the manifest reader the backend's install uses (`invalid_manifest` and the other install
  reasons), which ships in the SDK, so every check that reads only the document runs here too, with a source
  manifest's placeholder `sha256` (`REPLACED_BY_CI`) replaced by the hash of `--dll`, and a `deployment` section is
  judged by the rule the install applies. It then runs the tool's own pre-flight against the DLL, through
  `MetadataLoadContext`, so no plugin code executes.
- It then reads the `declared` section as the install reads it, in both modes and before the comparison below. A section
  the install's reading of the manifest refuses is rejected with `invalid_declaration` and the backend's reason. The
  tool's reading of the section does not judge the parts as the install does: it passes a trigger type id or an alert
  subscriber name declared twice, and a block with a port that is both an input and an output or a shape the workflow
  library refuses, which the install refuses. A built manifest, one that names `builds` or whose `sha256` is not the
  placeholder `REPLACED_BY_CI`, without the section is rejected with `declaration_missing`. A source manifest, one with
  no `builds` and the placeholder `sha256`, wherever it lies, passes without the section and the tool writes one line to
  standard error: the manifest has no declared section, `pack` or the build writes it, and a host refuses a release
  without it. The manifest in a build directory stays a source manifest, because `declare` leaves the placeholder as it
  is. `pack` does not change it: it writes the built manifest to `<out>/reeve-plugin.json`, and the install gate's
  judgement of the declaration is made for that file.
- Unless `--metadata-only` is given, it then loads the plugin's code in this process with the pool host's describer, as
  `declare` does, and compares what the code declares with the manifest's `declared` section. A build `declare` would
  refuse, among them a plugin that uses a host type the tool's SDK does not have (`preflight_host_type_missing`), is
  rejected with `declaration_failed`. A section that differs from the code is rejected with
  `declaration_mismatch`, naming the member path of the first difference and no
  value ("The manifest's declaration differs from the code at `factory.displayName`. Pack the plugin again.").
  `--metadata-only` skips the comparison, so no plugin code runs.
- An assembly with no `IPluginFactory` passes when it exports a workflow block, trigger or alert subscriber
  registration, as a `Block` or `Trigger` plugin does. Its manifest's backend floor is still checked.
- It refuses a `pluginTypeId` that contains `:` or is `.` or `..` (`preflight_reserved_storage_namespace`), as the
  host does at install.
- It prints `{"status":"ok"}` on success (exit 0) or the structured `PreflightValidationFailure` JSON on rejection
  (exit 3), for the declaration codes too. It contacts no backend and uploads nothing.

### `test`: run the plugin's test project

```bash
reeve-plugindev test --project <path-to-plugin-csproj-folder>
```

A wrapper around `dotnet test <project>/tests`. Authors normally run `dotnet test` directly.

### `deploy validate` and `deploy render`: check a sidecar deployment

```bash
reeve-plugindev deploy validate <manifest> [--schema <path>]
reeve-plugindev deploy render <manifest> --provider kubernetes|compose|manual [--out <dir>] \
    [--gateway-url <url>] [--reveal-token] [--params <json>] [--plugin-type-id <id>]
```

`validate` checks the manifest's `deployment` section offline against the published `deployment.schema.json`
(embedded in the tool, `--schema` overrides it), the strict parser of the `reeve-workloads` library and the Reeve extension validator. It prints PASS or FAIL with pointer
paths, and exits 0 when valid and 1 when not. `render` produces the deployment artifacts (Kubernetes objects, a
Compose service or Helm values) from the same desired-spec and renderer registry the backend's Manual provider uses. A
revealed token is the placeholder `rwt_PLACEHOLDER`, never a real credential. Extra trusted root certificates come from
the `Tls__TrustedCaCertificates` environment variable as a single-line PEM with line breaks written as `\n`.

### `observe replay`: prove an adapter observer

Replays a frame file into two copies of your plugin in memory: the owner receives every frame the way the host delivers it
(private kinds through the data-frame ingestor, `state`, `discovered` and snapshot frames through the telemetry
ingestor), the follower observes the frames of the kinds the plugin replicates, and the tool compares what the follower builds with what the owner builds.
It needs no Redis and has no transport options; the transport between replicas is the host's and is not covered by the
replay. See [proving your observer](plugin-authoring.md#proving-your-observer-reeve-plugindev-observe-replay).

### `declare`: write what a build declares into its manifest

```bash
reeve-plugindev declare --manifest <path>
```

- The manifest's directory is the root. Without `builds` the tool describes `<root>/<dllAssetName>`; with `builds` it
  describes `<root>/<targetFramework>/<dllAssetName>` for every entry and refuses builds that declare different
  things, naming both frameworks and the member path of the first difference.
- It loads the build the way the plugin host does, reads the factory, the workflow blocks, the triggers and the alert
  subscribers, and writes the result into the manifest's `declared` section. Every other member keeps its place. The
  file is written indented with a final newline, and it is not touched when the text does not change.
- It refuses, with `declare: <reason>` on stderr and exit code 1, a build that needs an assembly that is neither among
  its files nor provided by the plugin host (the message names it), a build that uses a type of a host-shared assembly
  that the tool's SDK does not have (`preflight_host_type_missing`, the message names the type), an assembly that
  exports more than one plugin type, a plugin type id that differs from the manifest's, a build that references a newer
  `Reeve.PluginAbstractions` than the tool carries, a factory that fails to describe itself, a build whose types do not
  all load, and a declaration the backend's readers or its checks on a factory would refuse, which the message starts
  with `invalid_declaration:`. A `wasm` manifest declares nothing and is refused.
- What the plugin host provides is computed from the tool's own SDK: the assemblies in the SDK's host-shared list
  (`Reeve.PluginPackaging`), every assembly they reference transitively that ships beside the tool, and the shared frameworks the tool
  runs on.

### `pack`: publish one build per target framework

```bash
reeve-plugindev pack \
    --project <path-to-plugin.csproj> \
    [--manifest <path>] [--out reeve-plugin-pack] \
    (--key <pem> [--signed-by <label>] | --unsigned) [--version <semver>]
```

- It publishes each evaluated target framework into `<out>/<tfm>/`, strips the host-shared assemblies and what is
  reachable only through them, deletes the debug symbols (`.pdb`), and writes `<out>/reeve-plugin.json` (with
  `builds`) and `<out>/layer.tar`.
- `--version` defaults to the `GITHUB_REF_NAME` environment variable when `GITHUB_REF_TYPE` is `tag` (a `cast/v1.2.3`
  or `v1.2.3` tag is read as `1.2.3`), then to the manifest's `version`. Anything that is not SemVer is refused.
- Exactly one of `--key` and `--unsigned` is required. `--unsigned` writes builds without a signature and prints a
  warning on stderr. A host that requires signatures refuses such a release. Any other host records it as unsigned
  and, on an update from a verified release, raises the critical `signature_dropped` anomaly.
- `--key` is an Ed25519 private key in PEM, the file `openssl genpkey -algorithm Ed25519` writes. Each build's
  signature covers the listing of every file in that build's directory; see
  [signing](../reference/plugin-distribution.md#signing).
- `--signed-by` sets the manifest's `signedBy` label, replacing one in the committed manifest. Without it a committed
  `signedBy` is kept, and with neither, `--key` is refused. The host compares the label with the one on the trusted
  key and flags a release whose label differs from the previous one, so a repository that signs with the `reeve` key
  passes `--signed-by reeve` on every release.
- `pack` needs `pluginTypeId` in the source manifest and publishes with `-p:ReeveDeclareOnBuild=false`, so a build step
  that declares does not run inside it. After publishing and stripping each build it describes the entry assembly
  with the pool host's describer, as `declare` does, and refuses what `declare` refuses (an assembly it does not ship
  and the plugin host does not provide, a host type the tool's SDK does not have (`preflight_host_type_missing`), a
  newer `Reeve.PluginAbstractions` than the tool's own, several exported plugin types, a factory whose type id is not
  the manifest's, a describer failure, a declaration the readers refuse, which the message starts with
  `invalid_declaration:`). Loading runs the build's code: its `IPluginRegistration`, the factory's properties and any
  static constructors they reach.
- The builds of one release must declare the same thing. `pack` writes that declaration as the manifest's `declared`
  section and refuses frameworks that differ, naming both and the member path of the first difference
  (`factory.description`) but no value. Every framework is described in one process, so only code that differs between
  frameworks is caught; a text read from the environment or the runtime is recorded as the packing machine answers it.
  The source manifest is never written.
- The written manifest is parsed as the backend parses it. A problem in `declared` is refused as
  `invalid_declaration`, and a manifest over 1 MiB, measured as written (indented), as `manifest_too_large`.
- From the declared factory `pack` applies the install check to the manifest's `hosts` and the factory's
  `RequestedHosts`: each token must name exactly one `Text` or `Password` field of its `ConfigurationSchema`. A refusal
  names the fault code (`UndeclaredField`, `AmbiguousField`, `UnsupportedFieldType`, `ConflictingModes` for one field
  read as both a URL and a host, `NoFactory` for a declaration without a factory) and writes nothing to `--out`. A
  malformed token or an unknown mode is refused as `invalid_manifest` by the manifest parser.
- The host's rules for tokens are in [config host tokens](../reference/plugins.md#config-host-tokens).
- `--out` is created if absent and replaced only when it holds a previous `pack` output. Any other content makes
  `pack` refuse before it publishes. Every refusal exits with code 1. The
  [authoring guide](plugin-authoring.md#publishing-builds-for-several-runtimes-reeve-plugindev-pack) lists what it
  strips and refuses.

#### Signing is not optional

`pack` refuses to run without `--key` unless `--unsigned` is passed, which it announces on stderr. It refuses `--key`
without a signer label (`--signed-by`, or a `signedBy` already in the manifest), and it refuses `--unsigned` together
with either. A release job therefore has to decide, and the recipe below decides in the open: it fetches the key first,
fails a release in your own repository when the key is missing, and checks the manifest it got back. Without those
steps a release could go out unsigned, and every host that has verified the previous release raises
`signature_dropped` and asks for confirmation.

#### A release job

If the plugin has a sidecar, the image digest goes into a copy of the manifest before `pack`, because `pack` refuses a
manifest the backend's manifest parser refuses, and a `sha256:REPLACED_BY_CI` digest is one.

This is the shape of the GitHub Actions step in the plugin template. The repository secret
`REEVE_PLUGIN_SIGNING_KEY` holds the Ed25519 private key in PEM form, and the repository variable
`REEVE_PLUGIN_SIGNED_BY` holds the label of your trusted signing key. A third-party publisher sets its own label. The
`reeve` label belongs to the official key.

```bash
# 0. The signing key, before anything is built. A fork has no access to the secret.
if [ -n "${SIGNING_KEY:-}" ]; then
  : "${SIGNED_BY:?set the REEVE_PLUGIN_SIGNED_BY variable to the label of your trusted signing key}"
  KEY_FILE="$(mktemp)"; printf '%s\n' "$SIGNING_KEY" > "$KEY_FILE"
elif [ "${ALLOW_UNSIGNED:-}" != "true" ]; then
  echo "ERROR: no signing key for release $GITHUB_REF_NAME"; exit 1
fi

VERSION="${GITHUB_REF_NAME##*/}"; VERSION="${VERSION#v}"

# 1. Stamp what only the pipeline knows (a plugin with a sidecar; others skip this).
printf '%s' "$ADAPTER_IMAGE_DIGEST" | grep -Eq '^sha256:[0-9a-f]{64}$' && ! printf '%s' "$ADAPTER_IMAGE_DIGEST" | grep -Eq '^sha256:0+$' \
  || { echo "ERROR: '$ADAPTER_IMAGE_DIGEST' is not a real image digest"; exit 1; }
jq --arg d "$ADAPTER_IMAGE_DIGEST" '.deployment.workloads[0].image.digest=$d' \
   reeve-plugin.json > reeve-plugin.stamped.json

# 2. Pack and sign.
if [ -n "${KEY_FILE:-}" ]; then
  set -- --key "$KEY_FILE" --signed-by "$SIGNED_BY"
else
  set -- --unsigned
fi
reeve-plugindev pack --project src/MyPlugin/MyPlugin.csproj --manifest reeve-plugin.stamped.json \
    --out pack-out --version "$VERSION" "$@"

# 3. Assert what the host will look for, on the manifest pack wrote.
if [ -n "${KEY_FILE:-}" ]; then
  jq -e --arg by "$SIGNED_BY" '(.builds | length > 0 and all(has("signature"))) and .signedBy == $by' \
    pack-out/reeve-plugin.json > /dev/null || { echo "ERROR: the packed manifest is not signed as $SIGNED_BY"; exit 1; }
fi

# 4. Publish. pack names the layer layer.tar.
cp pack-out/reeve-plugin.json reeve-plugin.json
cp pack-out/layer.tar plugin-layer.tar
oras push "$IMAGE:$VERSION" \
    --config reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json \
    plugin-layer.tar:application/vnd.reeve.plugin.layer.v1.tar
```

`pack` signs inside, so nothing edits the manifest after it. The size check against the 50 MB extraction cap is also
inside `pack`. Plugins without a sidecar skip step 1 and pass `--manifest reeve-plugin.json`.

`tools/sign-plugin.sh <build-directory> <private-key.pem>` in the repository prints the base64 Ed25519 signature
`pack` writes for a build: the one over the listing of the directory's files. It refuses a directory that holds a
`.pdb`, because the host does not extract debug symbols and such a signature never verifies. Given a single file
(`<plugin.dll>` or `<module.wasm>`) it signs the file's lowercase-hex SHA-256 instead, the `signature` of a
single-file artefact.

## Output streams

Standard output carries what a caller reads as the result of a command: the JSON verdict of `validate`, whether it is
`{"status":"ok"}` or a rejection; the report of `deploy validate`, `PASS` or `FAIL` with its problems; the rendered
artifacts of `deploy render`; the report of `observe replay`, a failing verdict included; and the usage that a help
request prints. `watch` and `test` pass the standard output of the `dotnet` processes they start through to standard
output.

Standard error carries the tool's own messages: every log line (information, warning, failure), a refusal or failure
text such as a missing file or argument, an unknown subcommand, and the unexpected error with its stack trace. `watch`
and `test` pass the standard error of those `dotnet` processes through to standard error. The tool's own messages are
written synchronously, so they are complete when the process exits.

A help request is `--help`, `-h` or `help` as the only argument after a known command, or after the first argument of
`deploy` and `observe`. It prints the command's usage to standard output and exits 0: a command with a usage of its own
prints that, any other prints the tool's. An unknown command is refused with exit 2 whatever follows it.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | An unexpected error (written with its stack trace); a missing required flag (one line and the usage, no stack trace); a `pack` or `declare` refusal, a `pack` project, manifest or key file that does not exist included; a `validate` manifest that cannot be parsed; or a `deploy validate` or `deploy render` manifest that does not exist, cannot be read or is invalid |
| 2 | No subcommand or an unknown one; a `watch` project directory, a `test` project's `tests` folder, a `validate` manifest or DLL, or a `declare` manifest that does not exist; a missing `deploy` manifest argument or `deploy render` provider, or an unknown provider; or an `observe replay` that was refused its usage or could not certify anything |
| 3 | Pre-flight validation rejected the candidate (`validate`), or an `observe replay` verdict of failure |

## Auth header for protected backends

When the target backend requires authentication, which is the default, pass `--auth-header "Bearer <token>"`. The
token must be a session token or a personal access token whose scope includes `integrations.manage` (see
[API authentication](../architecture/security/authentication.md)).

## Trust model

The tool is an HTTP client of the host's existing reload endpoint. It never calls into the host's plugin instance
manager directly and never bypasses authentication. A plugin reloaded by `reeve-plugindev watch` goes through the same
pipeline as one reloaded by an admin clicking the button: the host judges the target (version floor, manifest and the
pool's verification of the build), drain capture (if the running instance implements `IPluginDrainable`), stop, start
of the new build in the pool, and restore (if drained).

Some commands run the plugin's own code in the tool's process, with the permissions of the user who runs them: `declare`
and `pack` load each build to describe it (its registration, the factory's properties and the static constructors they
reach), `validate` does so unless `--metadata-only` is given, and `test` and `observe replay` run the plugin's tests and
the plugin itself. `deploy` runs none, and `watch` runs none itself but builds the project, and a build can run any step
the project defines. Run `declare`, `pack` and the default `validate` only on source you trust, in a disposable
environment such as a CI job when the source is a third party's, and use `validate --metadata-only` to inspect an
artifact without running it.
