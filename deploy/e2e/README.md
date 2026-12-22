# End-to-end stack

This directory holds the scripts that start the stack the Playwright end-to-end suite runs against, and a separate
three-replica observation run. The end-to-end guide in
[docs/development/e2e-testing.md](../../docs/development/e2e-testing.md) explains how to run the suite itself.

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
4. `docker compose up -d --build` (`--no-build` skips the build), then waits for the backend to answer on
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

Every native plugin type runs in the pool `default`, the service `default-pool` that runs `Reeve.PluginHost` from the
published e2e image and connects to the backend with a development token written in the compose file (the stack is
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

## The three-replica observation run

`deploy/e2e/observation-multi.sh` proves workload observation replication end to end on `deploy/docker-compose.yml`,
`deploy/docker-compose.multi.yml` and `deploy/docker-compose.observation.yml`: three backends over one PostgreSQL and
one Redis, a plugin pool and a registry for the fixture. The script builds the plugin pool image from the same sources
as the backend, selects the Manual workload provider, deploys the pool through
`POST /api/plugins/pools`, reads the pool's token from its revealed `env` artifact and runs the pool container on the
stack's network, waits until it is connected and makes it the default before it installs the fixture. Observation replication is on by default, and the poll
and checkpoint intervals are shortened. No CI job runs it. Run it by hand.

**It is destructive.** See [What it destroys](#what-it-destroys) before the first run.

`docker-compose.multi.yml` is also the general local multi-replica overlay, so its replication settings are
`${VAR:-default}` like every other tunable in it. The shortened intervals are for this test only. The product defaults
are a 250 ms poll and a 60 s checkpoint, and a real deployment should not carry the overlay's numbers. The variables are
`WORKLOADS_OBSERVATION_POLL_MS` (replica 1), `WORKLOADS_OBSERVATION_FOLLOWER_POLL_MS` (replicas 2 and 3) and
`WORKLOADS_OBSERVATION_CHECKPOINT_SECONDS`.

The overlay also puts a plain round-robin nginx (`deploy/balancer/nginx.conf`) between the frontend and the three
backends, with no session affinity, so the browser's requests rotate across the replicas as they do behind an
affinity-free ingress. nginx open source counts only connect errors and timeouts as failures, so a replica that is
listening but failing `/health/ready` stays in rotation, unlike behind the chart's readiness probe. A replica in safe
mode is refused by its own fence middleware instead (503 `replica_not_serving`), and nginx retries that on a peer for
idempotent methods. Each response names the replica that served it in `X-Reeve-Upstream`. The replicas trust two
forwarded hops from `TRUST_SUBNETS`; when it is empty, the backend trusts the private ranges (loopback, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `fc00::/7`). Set it to the project network's subnet if Docker
allocates elsewhere, or if you want that default range to stop trusting every other container on it, such as workload
sidecars and the Docker gateway. The observation run talks to each backend's own port and does not start the balancer.

### Fixtures

| Fixture | What it is |
|---|---|
| `backend/tests/Fixtures/PluginWithObserver` | A plugin that ingests state frames, observes them on every other replica, checkpoints, and exposes a command path that calls `CatchUpAsync` |
| `tools/obs-e2e-adapter` | A console over `WorkloadSessionClient` that dials `/ws/workloads/{instanceId}` and is driven by lines on stdin |

The script publishes the plugin to a registry of its own stack (`docker-compose.observation.yml` adds it on the project
network and allows it on the three replicas) with the `declared` section that `reeve-plugindev declare` wrote into its
manifest, adds that registry as a repository, and installs the plugin and creates
its instance through the API, as an operator does: it grants the three permissions the manifest requires and
acknowledges the workload consent and the unsigned install. The other replicas receive the plugin type through the
install itself. The plugin declares one workload. The orchestrator is set to the manual provider first, because the
adapter runs on the host. Nothing is pulled or deployed. The run needs `oras` and `tar` besides `docker`, `jq`, `curl`,
`dotnet` and `python3`, and a fresh stack: a second run over a stack that still holds the repository is refused when it
adds the repository again. The run then mints the instance's `rwt_` token through the API and points the adapter at
replica 1.

Before the scenarios, and again after the rolling restart, the script waits for the fixture's own route to answer on all
three replicas. A frame that reaches the gateway before its owning instance has started is dropped on purpose, so the
session would open with the plugin's opt-in off and the chain would carry nothing.

### Scenarios

**1. `CatchUpAsync` on a non-owner.** The adapter emits a burst of state frames against replica 1. As soon as replica 1
holds the new value, a command goes to replicas 2 and 3, which do not hold the session.

- The followers poll every `OBS_E2E_FOLLOWER_POLL_MS` (10 s by default, the highest value `PollIntervalMilliseconds`
  accepts), against 100 ms on replica 1. The window is therefore still open when the command lands, and only
  `CatchUpAsync` can close it.
- The fixture reports `appliedBefore` and `applied`, the frames it had applied on either side of the call. The run asserts
  that the call fetched at least `OBS_E2E_MIN_WINDOW` frames, half the burst by default.
- The value the replica commanded with must differ from the value it held before, and must be one the owner emitted in
  this attempt.
- `CatchUpAsync` catches up to what the owner has assigned to the chain, which can stop short of the last frame of a burst.
  A follower with nothing left to fetch is caught up, not broken. That attempt shows nothing and is retried with a fresh
  burst, up to `OBS_E2E_SCENARIO1_ATTEMPTS` times. A run in which no attempt left a real window fails.

**2. Rolling restart.** `backend`, `backend2` and `backend3` restart one at a time. Each restart is confirmed by the
container's start time and then waited to `/health/ready` before the next.

- Afterwards each replica must report, through `GET /api/devices/sources/{sourceId}`, a `workloadObservation` view of
  `Local` (replica 1, which the adapter reconnected to) or `Replicated` (replicas 2 and 3) that is complete.
- The adapter publishes `hallway=4242` and then `kitchen=77`, and the run waits until all three replicas hold
  `kitchen=77`. The owner's whole map is checked against what the adapter emitted, and the two followers are compared with the owner.
- The `observation-replication` health check is printed too. It answers Healthy when replication is disabled, so on its own
  it cannot tell a replicating replica from a silent one.

### What it destroys

The script runs the stack as compose project `deploy` and tears that project down, volumes included (`down -v`), when it
exits. That is the project the root README tells an operator to install into, so those volumes may be a household's
PostgreSQL, Redis and plugins.

- The script refuses to start when a `deploy` project is already up or its volumes exist, and names what it found. It also
  refuses when Docker cannot answer the question.
- `OBS_E2E_I_OWN_THIS_STACK=true` overrides the guard. The run then deletes that stack's data.
- Until the guard passes, the teardown does not run.
- `INT`, `TERM` and `EXIT` all run the teardown, so an interrupted run exits non-zero.

The backend reads the initial administrator password from `deploy/secrets/bootstrap-admin-password`, not from `deploy/.env`.

- With no `deploy/.env`, the script writes one with fresh random secrets, writes the matching administrator password to
  `deploy/secrets/bootstrap-admin-password`, and removes both when it ends.
- With a `deploy/.env` of your own, the script leaves it as it is. Create the secret files with
  `deploy/scripts/bootstrap-secrets.sh` and set `E2E_ADMIN_PASSWORD` to the content of
  `deploy/secrets/bootstrap-admin-password`.
- `OBS_E2E_KEEP_UP=true` leaves the stack and the generated files in place for inspection.
- On a failure the run prints the three replicas' observation health, the chain as `XRANGE` sees it, and the adapter's transcript.

A passing run takes a few minutes, most of it the two scenarios and the followers' poll interval, plus the image build when
it is not cached.

### Settings

An override may make the proof harder, never absent. The run refuses `OBS_E2E_SCENARIO1_ATTEMPTS=0`, `OBS_E2E_MIN_WINDOW=0`
and a window larger than the burst. The banner at the end names the attempt that carried scenario 1, the window it cleared
and the state the three replicas agreed on.

| Variable | Default | Meaning |
|---|---|---|
| `OBS_E2E_BURST` | 200 | State frames one scenario 1 attempt sends at once (at least 2) |
| `OBS_E2E_MIN_WINDOW` | half the burst | Frames one catch-up must fetch for an attempt to count (1 to the burst) |
| `OBS_E2E_SCENARIO1_ATTEMPTS` | 4 | Attempts before a run with no wide window fails (at least 1) |
| `OBS_E2E_SETTLE_SECONDS` | 1 | Pause for the owner to publish before the non-owners are commanded |
| `OBS_E2E_FOLLOWER_POLL_MS` | 10000 | The followers' poll interval, at its validated ceiling |
| `OBS_E2E_KEEP_UP` | false | Leave the stack up instead of tearing it down |
| `OBS_E2E_I_OWN_THIS_STACK` | false | Run against an existing `deploy` stack and destroy it |
| `E2E_ADMIN_PASSWORD` | the harness default | For a `deploy/.env` you brought yourself |

The `REEVE_*` variables the adapter reads are set for you. The adapter answers every publishing command with
`ok ... enqueued <n>`, or `error ... enqueued <n> of <m>` when its bounded publish channel dropped one, and the run
waits on the full anchored line, so a burst that lost frames fails the run.
