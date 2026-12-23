# End-to-end stack

This directory holds the scripts that start the stack the Playwright end-to-end suite runs against. The end-to-end
guide in [docs/development/e2e-testing.md](../../docs/development/e2e-testing.md) explains how to run the suite itself.

**Start the stack with `deploy/e2e/up.sh`, never with a bare `docker compose up`.**

## The device source

`deploy/docker-compose.e2e.yml` gives the suite a real backend, database, broker and the virtual-devices simulator. The backend keeps the plugin pools' cluster store in the schema `cluster` of that database, so the stack needs no second database and no setting for it.
The backend still has to discover the simulator's devices. Without that, the stack boots healthy, with every container
green and `/health/ready` returning 200, while `GET /api/plugins/types` returns `[]` and every spec that calls
`ensureVirtualDevicesPlugin()` fails before its first assertion.

The e2e stack closes that the way a real install does. It mounts the Docker socket and runs the Docker workload
provider, so `ensureVirtualDevicesPlugin()` installs the current virtual-devices release from a local OCI mirror at
runtime and the backend deploys the simulator itself. `docker-compose.e2e.yml` is a standalone file, not an overlay of
`docker-compose.yml`, so it carries the socket mount and the docker group itself, and `DOCKER_GID` is required.

`up.sh` runs, in order:

1. `fetch-device-source.sh`, which downloads the pinned virtual-devices release (and the notifications plugin) into
   `device-source/` and `notifications-source/`, with the artifact's `reeve-plugin.json` beside the unpacked layer.
   `reeve-plugindev declare` adds the manifest's `declared` section to it, so the directory the stack mounts holds a
   manifest with its section. It downloads again only when the artifact manifest's digest differs from the one
   recorded in `.fetched-digest`; `FORCE=1` fetches and declares the directory again regardless.
2. `mirror-artifacts.sh`, which starts a local `registry:2` container and puts the release's artifact and image
   into it, which is what the specs install. The plugin artifact goes through `declare-artifact.sh`; the image is
   copied with `oras cp`. The mirror's port is published on every interface, because the backend container reaches it
   through `host.docker.internal`, the host's bridge address. It accepts pushes without authentication, so keep the
   machine off untrusted networks while the stack runs.
3. The plugin pool image: `docker build --target plugin-pool` from the checkout (with `--no-build`, the image
   `E2E_POOL_IMAGE` names, default `reeve-e2e-plugin-pool:local`, must exist), pushed to the mirror as
   `reeve-iot/reeve-plugin-pool:e2e`. Its digest is exported as `E2E_POOL_IMAGE_DIGEST` (and written to `GITHUB_ENV`
   in CI), and the backend takes it as the digest of the product image `plugin-pool`, so a pool the specs deploy through
   the Docker provider runs the backend's own build from the mirror.
4. `push-native-plugin.sh`, which builds the plugin in `native-plugin/`, a small C program, against the library in the
   pool image, packs and signs it in two versions with a key made for this run, and pushes both to the mirror as
   `e2e/native-lamp`. The public key is an annotation of the artifact, where `native-plugin.spec.ts` reads it.
5. `docker compose up -d --build` (`--no-build` skips the build), then waits for the backend to answer on
   `127.0.0.1:${BACKEND_PORT:-5000}`, then seeds the row of the pool `default` through the test-only endpoint `POST /api/test/plugins/pools/default`
   (the row holds the hash of the stack's pool token, is the default pool and holds every native type the backend
   loaded), then waits for the `default-pool` service to be healthy. `E2E_UP_TIMEOUT_S` (default 600)
   bounds the waits, and `up.sh` stops early when the backend or the pool container exits. The pool's healthcheck asks
   the pool's health endpoint (`/healthz` on `REEVE_POOL_HEALTH_PORT`), which answers 200 while its Orleans silo is
   active, so the suite starts only once a native type can start.

The shared stack rotates the bootstrap administrator password between runs. `POST /api/test/reset` restores the
default before a spec run.

### Pinned versions

`VIRTUAL_DEVICES_VERSION` pins the simulator plugin and its image, and `NOTIFICATIONS_PLUGIN_VERSION` pins the
notifications plugin. The preflight `docker pull` of the CI job, `fetch-device-source.sh`,
`mirror-artifacts.sh` and `tools/visual-stack.sh` all read the first and must agree, because a mismatch is invisible from
inside the stack: nothing in the stack checks the version. `up.sh` waits for the backend to answer, and the backend logs
`Hot-registered native plugin type 'virtual-devices' ... version <version> ...` at the install and `Registered plugin
type virtual-devices <version> from its manifest` at a later boot of a stack that kept its data, whatever the version.
What surfaces instead is `virtual-devices releases in the mirror: Expected > 0, Received 0` in the suite's global
setup, long after the mirrored release was refused at sync.

A pin goes bad in three ways.

- **The backend refuses the manifest.** The log reads `Plugin OCI sync: repo ... manifest invalid (invalid_manifest);
  skipping.` and the release never appears in a listing. Check a candidate's `reeve-plugin.json` with
  `reeve-plugindev declare` and the schemas in the `schemas/` folder of [the SDK repository](https://github.com/reeve-iot/reeve-sdk) before pinning it.

- **The plugin was built against an older SDK.** The release lists and installs, then every start attempt fails with
  `System.MissingMethodException: Method not found: ...` and the harness reports `Timed out waiting for plugin to be
  healthy`. The backend log shows `Hot-registered native plugin type 'virtual-devices'` (`Registered plugin type
  virtual-devices <version> from its manifest` after a restart) followed by `Failed to start plugin instance` and a
  retry loop, so "the plugin is missing" is the wrong theory. Confirm it with:

  ```bash
  COMPOSE_PROJECT_NAME=reeve-e2e docker compose -f deploy/docker-compose.e2e.yml logs backend | grep -i missingmethod
  ```

  Nothing rebuilds a published tag. Rebuild the plugin against the current `Reeve.PluginAbstractions`, release it, and
  raise `VIRTUAL_DEVICES_VERSION`.

- **The release declares no SDK floor, or one this host cannot meet.** The backend refuses it with `sdk_floor_missing`,
  `sdk_major_mismatch` or `sdk_too_old`. Pin a release built on the SDK version the host compiles against. The
  notifications plugin has its own pin, `NOTIFICATIONS_PLUGIN_VERSION`, in `fetch-device-source.sh`.

### Credentials and registry settings

The scripts read the release from the registry that hosts the plugin repository. `PLUGIN_REPO`,
`NOTIFICATIONS_PLUGIN_REPO`, `REGISTRY`, `SRC_REGISTRY` and `MIRROR_REGISTRY` select the repositories and registries.

| Variable | Default | Meaning |
|---|---|---|
| `REEVE_REGISTRY_USER` | `reeve` | User name for the source registry |
| `REEVE_REGISTRY_TOKEN` | unset | Token for the source registry. When unset, the mirror step and the plugin download use `GITHUB_TOKEN` if it is set |
| `MIRROR_USE_DOCKER_CREDS` | unset | Set to `1` to read the Docker credential store instead |
| `MIRROR_CONTAINER` | `reeve-e2e-mirror` | Name of the local `registry:2` mirror container |

`declare-artifact.sh` needs `oras` (or Docker), `jq`, `tar` and the .NET SDK, because it installs and runs
`Reeve.PluginDev` (the SDK version in `Directory.Packages.props`, command `reeve-plugindev`) from nuget.org once per
run. It stops with the tool's message when `declare` refuses the artifact. The backend image carries
`Reeve.PluginHost.deps.json`, which the pool process resolves its assemblies from, and the image build fails without it.

The mirror step hands the credentials to `oras` through a temporary registry configuration with mode 600 that is removed
on exit, never on the command line.

### Running in CI

`.github/workflows/e2e.yml` runs the same steps on a GitHub-hosted runner: it pulls the virtual-devices simulator
image, runs `deploy/e2e/up.sh`, and sets `E2E_COMPOSE_NETWORK` and `E2E_WORKLOAD_GATEWAY_URL` so the orchestrator
places workloads on the stack's network.

Every native plugin type runs in the pool `default`, the service `default-pool` that runs the plugin pool image
`up.sh` built and connects to the backend with a development token written in the compose file (the stack is
throwaway). The backend reads the same token as `E2E__PoolToken`, only the test-only seed endpoint uses it, and the
pool row it writes survives a reset of the database. The pool restarts on every exit (`restart: unless-stopped`), which a spec that restarts the backend needs,
and the backend depends on it. The one suite
proves that the released builds of both plugins the stack installs load and run there: their install and start, device
commands and notifications. The job has one leg with its own compose project, network and report artifact
(`e2e-reports-full`).

`.github/workflows/e2e-kubernetes.yml` is a second job, started by hand, that runs the specs tagged `@replicas` on a `kind` cluster:
`kubernetes-up.sh cluster` creates it, `kubernetes-up.sh deploy` installs the chart with `kubernetes/values.yaml`, and
`push-pool-image.sh` (which `up.sh` also calls) pushes the pool image to the mirror and prints its digest, and
`push-probe-plugin.sh` pushes the probe fixture that `probe-plugin/build.sh` built there
([the Kubernetes job](../../docs/development/e2e-testing.md#the-kubernetes-job)).

`up.sh` and the log and teardown steps take the compose files from `COMPOSE_FILE`, which defaults to
`deploy/docker-compose.e2e.yml`; `up.sh` refuses a `COMPOSE_FILE` whose first entry is not a path ending in
`deploy/docker-compose.e2e.yml`, so an exported `COMPOSE_FILE` never brings up another stack.

The full suite runs every night, on a pull request or a push to `main` or a `release/` branch that changes the backend, the frontend,
`services/adapter-protocol/` or the E2E stack in `deploy/`, and by hand (Actions, E2E).

### Other scripts

| Script | Purpose |
|---|---|
| `declare-artifact.sh` | Takes a source and a target artifact reference, adds the `declared` section to the artifact's `reeve-plugin.json` with `reeve-plugindev declare`, and pushes the result to the target with the layer blob unchanged, so the DLL's signature holds and only the manifest's digest differs |
| `admin-session.sh` | Signs in as the administrator, rotating the bootstrap password, and writes a cookie jar |
| `configure-orchestrator.sh` | Selects and configures the Docker workload provider through the API |
| `check-provider.sh` | Confirms the provider is Docker and the gateway answers |
