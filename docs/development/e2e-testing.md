# Testing

## The tiers

| Tier | Runner | Subject | May assume |
| --- | --- | --- | --- |
| Backend unit | xUnit v3 with AwesomeAssertions and NSubstitute | One class and its collaborators | Nothing about the database provider. Much of this tier runs on the in-memory provider |
| Backend integration (API) | xUnit v3 over the real application | The whole stack | Containerised PostgreSQL/TimescaleDB and Redis. In-memory or file-database substitutes for persistence or session storage are not allowed |
| Backend integration (infrastructure) | xUnit v3 | The persistence layer | A throwaway database force-dropped and recreated per test, with the real migration applied |
| Frontend unit | Vitest with Testing Library and a request-mocking service worker | Components and pure modules | One shared module registry per worker. Charts do not render |
| Mobile unit | xUnit v3 against the platform-free core project only | View models and services | No page, host, activity or container can be constructed |
| End-to-end | Playwright against a real stack | Business outcomes | Serial execution, one worker, database reset before each test |

Continuous integration (`.github/workflows/ci.yml`) runs the unit tiers, the integration tiers and the full Playwright
suite (`.github/workflows/e2e.yml`) every night on the newest `main`, and on every pull request and push to `main` or a
`release/` branch that changes a path the tier depends on.
The Playwright suite can also be started by hand from the Actions tab. Locally, run the tests your change can reach;
[getting started](getting-started.md#test) has the commands.

## Testing rules

### What a test proves

- Write the failing test first and confirm it fails for the right reason. A refusal test pins the specific failure
  (error code or exception type), or it passes as soon as the code breaks in a different way.
- Cover the negative case next to the happy path: a check that still passes when the enforcement is deleted proves
  nothing.
- Assert the full expected set when you assert that something is absent, or the assertion holds for any input.
- A test executes the production code. One that re-implements the production predicate cannot go red when production
  changes.
- A test of a Redis- or PostgreSQL-backed store runs against the real store. A test double for a collaborator is fine.
- Golden constants stay as they are. New behaviour gets new, non-golden cases.

### Persistence and schema

- A test context that applies a migration must register the TimescaleDB provider, or schema creation throws on the
  first hypertable operation even though the model builds.
- After a change to entity shape, mapping or keys, run the full unit project and the integration tiers. The unit tier
  cannot see provider-level breakage.
- The idempotent migration script is proved by generating it through the design-time factory and running it twice
  against an empty database: the first run provisions every migration and the second is a no-op. Applying migrations
  the normal way does not exercise that path.
- A migration that inserts seed rows must be declared in the reset snapshot list used by the API test factory.

### Time

- Test time-dependent behaviour by setting or advancing the injectable clock, never by sleeping. Fixed sleeps waiting
  for asynchronous persistence are a flake source. Poll on the observable condition instead.
- Return the current instant from a substitute clock rather than a captured value, or it goes stale during the test.
- A poll that waits for a bare status can match the state that existed before the command was issued. Poll for the
  transition, or for a value only the command could produce.

### End to end

- A functional spec proves its outcome through an observable system boundary: backend state, virtual-device state, a
  delivered mail message, an audit entry, an exported file, a broker topic payload or an execution log. A re-render
  after a request proves nothing.
- Feature specs carry no skip markers. A conditional skip on a genuinely missing prerequisite such as a credential is
  fine. A spec that is unconditionally skipped is a deferral, not coverage.
- Bring the stack up through `deploy/e2e/up.sh`, never a bare compose command. Compose alone gives the backend no
  device source, so every device-bound spec fails in setup against a stack whose containers are all healthy.
- Containers carry a per-stack name prefix so two stacks on one host cannot claim each other's containers.
- Read the machine-readable run report rather than the JUnit output when triaging. JUnit records a test that passed
  on retry as a plain pass.

### Frontend

- Run the suite in full, with no name filter. It runs without per-file isolation and shares one module registry per
  worker, so a narrow run hides cross-file mock races that show only in a full pass. If the full run runs out of
  memory, reduce concurrency or split the test file.
- Do not mock a shared module at file level, because the mock leaks into other files in load order. Assert against
  the real component with a real store, or use per-test request handlers.
- A module mocked globally in the setup file must be implemented with plain functions, not spies. Mocks are restored
  between tests, and a restored spy loses its implementation for every later file in that worker. Map and
  video-player libraries are mocked this way. Anything about real tiles, real fitting or real playback belongs in a
  browser test.
- Release fake timers after every test that installs them.
- The type check is a project-references build. A no-emit invocation uses different module resolution and passes
  while the build fails. Run the production build after the tests land and again after the final rebase.

### Mobile

- Tests target the platform-free core project. The UI head cannot be instantiated headlessly, so its proof is the
  head build plus a pass on a device.
- Do not modify the shared mobile test doubles. Add fakes in your own test file.
- Markup defects compile clean, pass the whole machine suite, then throw at runtime. The build used for the device
  pass must compile its markup, and a plain Debug build compiles none.

### Filters and coverage

- A test filter that excludes integration tests by name also drops any unit project whose class names contain that
  word. Check what a filter selected before trusting a green run.
- Coverage excludes migrations and the program entry point. There is no coverage threshold.

## Running the end-to-end suite

The stack is TimescaleDB, a test MQTT broker (built from `deploy/test-broker`), Redis, a mail catcher, a trace
collector, the virtual-devices simulator and the backend running the E2E image under the end-to-end environment.
`deploy/docker-compose.e2e.yml` defines it.

**The E2E image.** `backend/Dockerfile` has a target `e2e`: the production stage plus `Reeve.Api.E2E.dll`, which holds
the test controller, the settable clock and the plugin release-asset fixture. The suite therefore runs the bits that
ship, plus that assembly. A build without `--target` produces the production image, which does not contain it.

At startup the host adds the E2E surface when, and only when, the environment is `E2E`. It loads `Reeve.Api.E2E.dll`
from the application directory and lets the module that assembly declares register its controller, replace the clock
and put the asset fixture in front of the `github` HTTP client. Under `E2E` with the assembly missing, startup
refuses with `E2ESurfaceMissingException`, so a production image cannot be switched into the end-to-end environment.
Outside `E2E` the assembly is ignored even when present. The in-process integration tests reference the project, so a
factory under `E2E` gets the same surface.

### Running it locally

You need Docker with Compose, Node.js 26 and `oras`. From the repository root:

```bash
deploy/e2e/up.sh              # mirror artifacts, fetch the device source, build and start the stack
deploy/e2e/up.sh --no-build   # reuse the existing backend image

cd frontend
npm ci
npm run e2e:install           # browsers, first time only
npm run e2e                   # everything
npm run e2e:smoke             # the critical path
npm run e2e:functional        # the outcome-proving suite
npm run e2e:ui                # interactive
npm run e2e:debug             # step-through
```

`up.sh` exists because three things must happen before compose starts. The virtual-devices plugin artifact and its
simulator image are mirrored into a local registry, and that mirror is the tier's device source. The remaining
bind-mounted plugin binary is fetched. The plugin pool image is built from the checkout (unless `--no-build` is given,
when `E2E_POOL_IMAGE` names an image built already), pushed to the mirror, and its digest exported as
`E2E_POOL_IMAGE_DIGEST`, which the backend takes as the digest of the product image `plugin-pool`, so a pool the specs
deploy runs the backend's own build. Skipping any of them leaves a stack that reports every container healthy and fails
every device-bound or pool spec in setup. `up.sh` then starts every service but `default-pool`, waits for
`/api/auth/login-options` to answer, seeds the row of the pool `default` through the test-only
endpoint `POST /api/test/plugins/pools/default` (the row holds the hash of the stack's pool token, is the default pool
and holds every native type the backend loaded), starts `default-pool`, and waits for its healthcheck, which is the
file the pool writes while its Orleans silo is active. The pool starts only after its row exists, as a pool
Reeve deploys does: a pool whose token no row holds ends with exit code 5. Every native plugin type runs in that pool, and a start
fails at once while it is away. A reset of the database keeps the pool rows and their placements, the applications
(`core.workload_applications` and `core.workload_application_releases`) and the workload rows they own, and
`resetDatabase` of the specs calls the seed endpoint after every reset. A reset of every table (`scope=all`) keeps the
row of the pool `default` with its token and removes every other pool and every placement, which the seed endpoint
gives back. Both scopes keep the pool certificate authority (the `poolCluster` row of `integration.integration_settings`)
and remove the other integration settings. The `default-pool` process outlives every reset: a token the backend no
longer knows ends it with exit code 5, and a certificate authority the backend made again after a restart is one its
silo does not trust.

Stop the stack with `docker compose -f deploy/docker-compose.e2e.yml down`, and read the backend's log with the same
file and `logs backend`.

The workload specs attach to the compose network and call the backend by container name, so the compose project name
must match the variables they read. Set `COMPOSE_PROJECT_NAME=reeve-e2e` for `up.sh` and every later compose command,
and point the specs at that network:

```bash
cd frontend
E2E_ADMIN_USERNAME=admin E2E_ADMIN_PASSWORD='admin123!' E2E_STACK_PREFIX=reeve-e2e \
  E2E_COMPOSE_NETWORK=reeve-e2e_default E2E_WORKLOAD_GATEWAY_URL=ws://reeve-e2e-backend:8080 \
  E2E_APP_BASE_URL=http://127.0.0.1:5173 E2E_API_BASE_URL=http://127.0.0.1:5000 \
  E2E_MAILHOG_BASE_URL=http://127.0.0.1:8025 \
  E2E_MQTT_URL=mqtt://127.0.0.1:1885 E2E_MQTT_USERNAME=reeve E2E_MQTT_PASSWORD=reeve \
  E2E_RUNNER_ALIAS=host.docker.internal E2E_BLUEPRINT_SERVER_HOST=host.docker.internal \
  E2E_WEBHOOK_RECEIVER_HOST=host.docker.internal \
  E2E_VIRTUAL_DEVICES_BASE_URL=http://127.0.0.1:5179 \
  npx playwright test           # or: <spec path>, --grep @smoke
```

Without `E2E_ADMIN_PASSWORD` most specs skip and the rest throw. Two specs default the broker login to
`reeve`/`reeve`, which the test broker accepts; the `E2E_MQTT_*` variables override it. The compose
file gives the backend container `host.docker.internal:host-gateway` in `extra_hosts`, so the name resolves on Linux
without further setup.

Other settings in `frontend/playwright.config.ts`:

| Variable | Default | Effect |
| --- | --- | --- |
| `E2E_APP_BASE_URL` | `http://127.0.0.1:5173` | Where the app is served. Playwright builds and previews the SPA there unless `E2E_SKIP_FRONTEND_SERVER` is set |
| `E2E_API_BASE_URL` | `http://127.0.0.1:5000` | The backend the preview proxies to |
| `E2E_TEST_TIMEOUT_MS` | 60 s, 180 s when `CI` is set | Per-test timeout |
| `E2E_EXPECT_TIMEOUT_MS` | 15 s, 30 s when `CI` is set | Timeout of each `expect` |
| `E2E_GLOBAL_TIMEOUT_MS` | none, 3.25 h when `CI` is set | Whole-run timeout |
| `E2E_RUN_ID` | `local` | Suffix on test data, so two runs cannot collide |

With `CI` set, `forbidOnly` is on. The browsers need their system libraries. `npm run e2e:install` runs `playwright
install --with-deps`.

### The pool spec

`frontend/e2e/plugin-pools.spec.ts` deploys pools as Reeve applications through the Docker workload provider. Before
each test it resets the database, configures the Docker provider on the stack's network (`E2E_COMPOSE_NETWORK`, default
`reeve-e2e_default`) with the gateway URL `E2E_WORKLOAD_GATEWAY_URL` (default `ws://reeve-e2e-backend:8080`) and the
mirror of `ghcr.io` (`E2E_MIRROR_REGISTRY`, default `127.0.0.1:5010`), deletes every pool but `default`, moving its types
back first, and waits until `virtual-devices`, the pooled type the stack installs, runs in `default`. Its tests deploy a
pool in the panel and move the type to it, refuse its deletion while it holds the type, give it a new token and wait for
it to connect again, make it the default, and assign a type again after a reset. Each step is proved at the API, by
polling for the state a deploy, a restart or a move's walk produces. A deploy waits up to three minutes, because
the provider pulls the pool image from the mirror. No token is read: Reeve hands it to the pool's workload. The spec
switches off the trace, the screenshot and the video, and each test sets its own timeout. A pool a test leaves is
deleted after it and before the next one, which tears its workload down.

### In GitHub Actions

`.github/workflows/e2e.yml` runs the same steps. CI calls it every night, and on a pull request or a push to `main` or a
`release/` branch that changes the backend, the frontend, `services/adapter-protocol/` or the E2E stack in `deploy/`; it can also be
started by hand from the Actions tab (`workflow_dispatch`). It pulls the
virtual-devices simulator image, runs `deploy/e2e/up.sh`, which builds the images, starts the stack and waits for
`/api/auth/login-options`, installs the frontend and a Chromium build, and runs the Playwright suite.

Every native plugin type runs in the pool process, so the suite runs the `virtual-devices` and `notifications` plugin
types there. See the CI section of [deploy/e2e/README.md](../../deploy/e2e/README.md#running-in-ci).

### The Kubernetes job

`.github/workflows/e2e-kubernetes.yml` runs the specs tagged `@replicas` against Reeve on a `kind` cluster of three
nodes, one control-plane and two workers, with no node tainted. The Helm chart runs two backend replicas with the
Kubernetes workload provider, over a TimescaleDB, the chart's built-in Redis and a mail catcher in the cluster. Nothing
runs it except a hand start: CI calls it only when the CI run itself was started by hand, never on a pull request, a push
or the nightly. Start it from the Actions tab, or:

```bash
gh workflow run e2e-kubernetes.yml --ref <branch>
```

The images are built from the checkout (the backend's `e2e` target and the `plugin-pool` target, with a layer cache in
the Actions cache). The plugin artifacts and the pool image go to the same local mirror as the compose stack, which is
attached to the `kind` network; each node's containerd reads it over plain HTTP, and the backend takes the pool image's
digest from `Workloads:ProductImages:Components:plugin-pool` as it does on compose. The backend runs under the `E2E`
environment through `backend.environment`. Installed plugins go to a scratch directory of each backend replica
(`persistence.plugins` in `ephemeral` mode), since the chart's root filesystem is read-only; a replica that did not take
the install, or that restarted, fills its own from the copy in the database's object storage.

No pool container is written by hand. The support code (`frontend/e2e/support/pools.ts`) configures the Kubernetes
provider through the API, deploys the pool `replicas` with three replicas the way an operator does (the `plugin-pool`
preview, then `POST /api/plugins/pools`, both with the required parameters of the application type at their defaults),
waits until three silos are active, makes it the default and assigns every unplaced type to it. A pool or simulator
workload held for its configuration ends the wait at once with the workload's state message. It does that after every reset, which keeps the pool, so only a reset with `scope=all` costs a new
pool. The seed endpoint of the compose stack is not used here. The simulator is published by a NodePort Service the support
code applies, because the Kubernetes provider offers no host port; the runner reaches the backend through a NodePort
Service with client-IP affinity, so the test clock and the other per-replica test state stay on one replica. All
`kubectl` calls of the specs are in `frontend/e2e/support/kubernetes.ts`, which runs the binary at the absolute path in
`E2E_KUBECTL`; the global setup refuses a Kubernetes run without it. Before a spec deletes or restarts pool pods it
follows their logs into `followed/` under `E2E_KUBE_LOG_DIR`, which the job sets to the directory it uploads; without
it those specs fail.

The specs that only run here (`frontend/e2e/replicas.spec.ts`) skip themselves unless `E2E_WORKLOAD_PROVIDER=kubernetes`.
They delete the pool pod that hosts the virtual devices instance and assert that within a minute of the deletion the
instance runs on another silo and a command then reaches its device. They also roll the pool, wait for the old pods to
be gone and for the instance to sit on one new pod, and then assert that the device answers again within 30 seconds.
A command answered with 400 or 502 inside 10 seconds is repeated within the deadline, whatever it says. An attempt that
takes longer or gets no answer, and any other status, fails the spec at once. Every refused attempt is attached to the
test as `refused-command-attempts`.

One spec runs action flows of a pooled type while the type scope of a step and the instance are on different silos.
The type is the probe fixture (`tools/roll-harness/plugins/RollProbe`), which the job builds with the fixtures'
`build.sh` and pushes to the mirror with `deploy/e2e/push-probe-plugin.sh`. Its action `probe` does not answer until its
action `release` has run on the same instance, and one `release` frees one step. A scope exists only while a step runs,
so the spec holds three steps of one instance at once and reads where the pool holds their scopes and the instance
(`GET /api/test/pools/{poolId}/placement`). When all three scopes share the instance's silo, it tries again with a new
instance.

**A change whose behaviour depends on the number of pool or backend replicas tags its specs `@replicas`**, in the test
title (`test('... @replicas', ...)`), and the spec must also pass on compose, which runs everything. A spec that merely
uses a plugin is not tagged: it has to drive a pooled instance or a pooled type, where a second replica or silo can change
the outcome. Webhook-receiver tests are not tagged, because the receiver's queue lives in one backend replica.

If a step of the job fails with a message about a pod label, a `hosts.toml` or a name that does not resolve, it names the
assumption that did not hold. The artifact `e2e-reports-kubernetes` holds the Playwright reports, the log of every backend
and pool pod (all containers, with the container name as a prefix, and the previous log of a container that restarted),
`kubectl get events -A` and `kubectl describe pods -A`.

Support helpers live in `frontend/e2e/support/`: an authenticated API client, bootstrap credential handling, UI
helpers, broker publishing, virtual-device seeding and assertions, notification and mail helpers, workflow builders and
the clock control.

## The visual harness

`frontend/e2e/visual/` is a Playwright project that is not part of `npm run e2e`. It photographs the built SPA served
by `vite preview`, which proxies `/api` and `/hubs` (websockets included, because the camera's WebRTC signalling is
one) to a real backend running the virtual-devices plugin. Nothing is answered by a route handler. It is for changes
to what a screen looks like: capture a set before and after a change against one seeding, then compare.

```bash
tools/visual-stack.sh up       # start a compose-e2e stack for this checkout
tools/visual-stack.sh seed     # fill it with a fixed household
tools/visual.sh capture --out <dir> [--only start,scenes.basic] [--theme dark] [--viewports desktop,phone]
tools/visual.sh compare <before-dir> <after-dir> --out <dir>   # writes <dir>/compare.html
tools/visual-stack.sh down
```

`up` derives the compose project name (`reeve-visual-<checkout name>-<hash of its path>`) and a block of twelve ports
from the checkout path, so two checkouts never share a database. `VISUAL_PORT_BASE` moves the block if two paths
collide. The backend image is tagged `reeve-visual-backend:<hash of the files the Dockerfile copies>`. `up` builds it
when missing and reuses it otherwise, `E2E_BACKEND_IMAGE` overrides the tag, and `tools/visual-stack.sh prune` removes
tags no container uses. The stack needs about 3.5 GB while up, and its mirror and simulator ports are published on
the host, so keep the machine off untrusted networks while it runs.

The seed takes about three minutes. It empties the simulator and the database, pins the backend's test clock to a
fixed day, creates the devices, scenes, rooms, two accounts (`anna` in Basic mode and `tom` in Advanced mode) and five
automations each, replays 24 hourly steps of device history through the real command path, then waits until the
physical-device details and the workload session diagnostics have stayed unchanged for 35 seconds. A capture never
seeds. It reads the world from the stack and refuses a stack seeded by a different version of the harness. A seed
stamp in the accounts' preferences and a `stamp.json` in each capture directory let `compare` warn when its two sets
come from different seedings.

A screen that writes (a `restore` hook, such as the rename screens) is captured only when named in `--only`, one
worker at a time, and undoes its writes through the API afterwards. A screen that changes the account (the
`dashboard-rooms` pair) declares `cleanup`, which runs before and after it, and a `group`, whose screens run one after
another in a single worker.

**What fails a capture.** A page error, an `ErrorBoundary`, a blank page, text saying a page, device or resource is
not found, and any `/api/` answer of 400 or more (the sign-in page's own 401 excepted). A failed screen is not
photographed, and a capture does not retry.

**Determinism.** The browser clock is fixed to the backend's test clock, and the seed puts every timestamp at a fixed
offset from it, so "x min ago" and "Last seen" read the same on every capture. The only mask is on ids: every UUID in
the page text becomes one placeholder of the same shape, because the backend mints them at random.

**Drawers.** A Basic drawer scrolls inside itself, so a screen with `fitContent` waits until the drawer's height has
held for two seconds, grows the viewport by what is missing and photographs the whole panel. A drawer taller than
8000 px fails the capture.

**The launch set.** Screens with a `launch-` id, plus `login` and `change-password`, form the launch screenshot set. A
screen's `heights` cuts the picture to the viewport, and `'content'` grows it to the page.

The screens, viewports and file names are defined in `frontend/e2e/visual/screens.ts`, and the static mockups the
harness compares against are in `frontend/e2e/visual/mockups/`. Runs are bounded by `VISUAL_TIMEOUT_MIN` (default 60).

## Host roll harness

`tools/roll-harness/roll.py` rolls the three-replica stack (`deploy/docker-compose.yml`, `docker-compose.multi.yml`
and `docker-compose.roll.yml`) from an old release to the candidate, one replica at a time, and runs six checks on
every step. No CI job runs it. A contributor starts it by hand before changing anything that has to survive a rolling
upgrade. It takes about 35 minutes forwards only and 55 as a round trip.

**Running it.** It needs Docker with Compose and Buildx, `oras`, and a full clone with the release tags.
`BACKEND_IMAGE` is the registry path of the backend image without a tag, `ghcr.io/reeve-iot/reeve-backend` for the
published releases. The old side is pulled as `BACKEND_IMAGE:<version>`, the release's version without the `v`, and
`--check-image` refuses when that reference is not in the registry. The old side's pool is pulled the same way from
`POOL_IMAGE`, `ghcr.io/reeve-iot/reeve-plugin-pool` unless it is set. The harness reads Redis inside the Redis container
with the password of the stack's secret, never from a command line of the host.

```bash
export BACKEND_IMAGE=ghcr.io/reeve-iot/reeve-backend
python3 tools/roll-pair.py --check-image | tee roll-pair.txt
python3 tools/roll-harness/roll.py --project reeve-roll-local --pair-file roll-pair.txt --out roll-out
```

The driver joins the stack's network through `deploy/e2e/ci-join-network.sh`, so it expects to run in a container on
the same Docker daemon. `ROLL_JOIN_NETWORK=0` skips that step. `--self-test` on either script runs its own unit checks
without a stack. CI runs both self-tests in the build job.

**Pair.** `tools/roll-pair.py` picks the old release and the mode, and refuses a pair with a named reason: the old
core is below the candidate's, or equal with the old commit a strict ancestor of the candidate's. Releases are tags
`vX.Y.Z`, and release candidates are never the old side.

| State | Old side | Mode |
|---|---|---|
| `ReeveRollFrom` equals the candidate's own core and no other release carries it (a full-stop window: the release that sets `ReeveRollFrom` to its own core, before it is tagged) | none | `none`: the driver prints the reason, starts no stack and exits 0 |
| `ReeveRollFrom` names a released build below the candidate | `v<RollFrom>` | round trip: replace r3, r2, r1, then back r1, r2, r3 |
| `ReeveRollFrom` names a missing tag, or a core above the candidate's | | refused (exit 1) |
| Proof run, not on a tag: `ROLL_OLD_REF=v1.0.0` and `ROLL_FROM_OVERRIDE=1.0.0` | the named release | forwards only. The candidate is built with that roll-from, which must be at most the old release's core and the candidate's |

The driver builds the candidate from the commit (`tools/roll-harness/build-candidate.sh`, `REEVE_ROLL_FROM` build
argument), so it is the same source and Dockerfile as the release image but not the release bytes. The same script
builds the candidate's pool image (the `plugin-pool` target of that build) and the fixture plugins. A candidate
stamped with a `ReeveRollFrom` above the old replicas' core is the refused path. The host's own tests cover that
refusal, and the harness does not build it.

**The pool and the fixtures.** On the old release the harness selects the Manual workload provider with the gateway URL
`http://balancer:8080`, deploys the pool `roll` (`POST /api/plugins/pools` after the `plugin-pool` preview) and applies
its workload as an operator of the Manual provider does: it reveals the pool's env artifact
(`POST /api/workloads/{id}/artifacts/reveal?format=env`), which holds its settings and its token, refuses one that does
not hold exactly one `REEVE_POOL_TOKEN` of the token's form, writes its variables to an environment file only its user
can read, and starts the stack's `roll-pool` service with that file and the pool image of the build that rendered it.
The pool keeps its build while any replica runs it. Once no replica does, the harness reveals the env artifact again on a
replica of the build every replica runs and starts the pool on that build's image. Every replica is a client of the pool
whatever its build, but a call between two builds may fail
([builds that meet in a pool](../architecture/plugins.md#builds-that-meet-in-a-pool)). The harness therefore waits until
the pool list of each replica of the pool's build shows the pool connected, and sends the fixture's endpoint call to the
first of them.

The fixtures are native plugins in `tools/roll-harness/plugins/`, built against the SDK packages of
`Directory.Packages.props`, declared with `reeve-plugindev declare` and pushed unsigned with `oras` to the stack's
`registry:3` service, all installed into the pool `roll`, except `roll.probe`, which only
[the Kubernetes job](#the-kubernetes-job) installs. `roll.switch-endpoint` reports the switch `endpoint-switch-1`
when `ON` or `OFF` is posted to `/api/plugins/roll.switch-endpoint/switch`; that post is the only simulated input. Three
builds of `RollEcho` (`roll.echo-1` to `roll.echo-3`) each declare one workload with a password parameter and run
nothing. Check 5 updates the first on the forward leg and the second on the way back, and never the third, so the
parameter write of check 6 is not refused by a pending update.

**Checks.** A check fails only on a fact that exists when the replica is active, or on the answer of a command. None
polls for an absence.

| # | Check | Observer |
|---|---|---|
| 1 | sign-in and configuration write | a cookie issued by one replica is accepted by the others. A room, a helper and an automation written through a replica of each build answer 201 and are read back once on the other replicas |
| 2 | one owner per unit kind | the candidate's `unit:` capabilities contain every baseline one except the kinds the harness lists as removed (`REMOVED_UNIT_KINDS`). Each `reeve_cluster.owned` row of a baseline kind has a live owner holding its capability; a row of a listed kind is not judged |
| 3 | outsider refused | a candidate process started with `--roll-from-for-testing 99.0.0` exits 76 and records a `[window] ` reason with no consecutive failure and no member row. `/api/system/status` shows the replica as `Refused` with its `refusalReason` |
| 4 | an event fires once | a StateChange trigger on the switch the fixture reports. Per step the fire claim keys are cleared, OFF then ON is posted to the endpoint of one replica, every replica shows each state, and exactly one run and one `holder-claim:fire:*` key are expected. The stack widens `Workflow:Engine:FireDedupWindowSeconds` to 120 s so the key outlives the wait for the run |
| 5 | plugin update | on a mixed step an update of a deployment-bearing plugin answers 409 `host_builds_mixed` on a replica of each build. After the leg's last replacement the same call is accepted |
| 6 | parameter encryption | a fresh sentinel written to a workload parameter is absent from `workloads.workload_instances` and `enc:v1:` is present (a direct read) |

The driver exits 1 when a check fails and 2 on an infrastructure fault or an incomplete step. A check that did not run
is a failure.

## Test-only endpoints

These exist only on the E2E image under the end-to-end environment (see [the E2E image](#running-the-end-to-end-suite)).
The production image does not contain the controller, so no configuration maps them there. The E2E image booted under
any other environment ignores the assembly, which makes every one of them a silent 404, so fixtures should smoke-check
one before running.

| Endpoint | Effect |
| --- | --- |
| `POST /api/test/reset` | Truncates application and auth data except the migration ledger, clears cached sessions, disables the preserved plugin instance rows (the platform-owned one aside) so the recovery sweep restarts nothing, stops running plugin instances so no stale loop writes device metadata, waits for the outage records those stops queue, and leaves each spec to enable the instance it needs. It takes every table's exclusive lock without waiting and, when one is held, releases the rest and waits for that one alone, so it never holds a table a concurrent reader needs next. It then re-runs the initializer to restore migration-seeded rows and the bootstrap administrator, and resets the clock |
| `POST /api/test/clock` | Stops the clock at an absolute instant, body `{ "nowUtc": "…" }` |
| `POST /api/test/clock/reset` | Makes the clock follow the real time again |
| `POST /api/test/time/advance?seconds=N` | Stops the clock at its current answer plus `N` seconds |
| `GET /api/test/pools/{poolId}/placement?instanceId=…&pluginTypeId=…` | Answers which silos of the pool list an activation of the instance (`instances`: empty when it is not activated, two while it moves) and which silos hold type scopes of the type (`scopes`, empty when no step or other scope is open), each with its silo address and IP. 404 when the answering replica is not connected to the pool, 503 when a silo or the connection goes away during the read |

`POST /api/workflows/{id}/execute` is not test-only. It runs a workflow without a trigger for any caller holding the
automation-management permission, and defaults to debug mode so execution logs and step errors are available.

The test clock follows the real time until a spec sets or advances it, and again after a reset. While it stands still
the session-outage pass never marks a source: every `LastSeenAtUtc` equals the pass's read instant and the bound is
strict. A spec tagged `@replicas` does not set or advance the test clock, because that moves one replica only.

The workload gateway reads the same clock. Moving it forward past the 90-second heartbeat liveness window evicts the
simulator's session from presence while its socket stays open. The next spec's plugin start asks that socket to
reconnect, so that spec waits only for the simulator's reconnect.

Workflow expressions read it too: `${now}` and its fields in a run and in the expression preview are the test clock,
so a spec that depends on the hour sets the clock rather than reading the real time, and one tagged `@replicas` builds
its condition around the real time instead. A parked wait's condition is the exception: the waker evaluates it on the
database's clock.

## Determinism

- One worker, no parallelism. The database is reset before each test.
- Each run uses a unique run identifier so data from two runs cannot collide, and a per-stack container prefix so two
  stacks on one host cannot either.
- Health probes are `/health/live` and `/health/ready` returning plain-text `Healthy`. Every unmatched route,
  including a bare `/health`, returns RFC 7807 `application/problem+json` carrying a trace id. See
  [observability](../reference/observability.md#health-endpoints).

## Failure modes

| Symptom | Cause | Fix |
| --- | --- | --- |
| Every device-bound spec fails in setup, all containers healthy | The stack was brought up with a bare compose command, so there is no device source | Tear down and use `deploy/e2e/up.sh` |
| Every test-only endpoint returns 404 | The end-to-end environment was declared after the backend booted | Restart the backend container |
| The backend refuses to start with `E2ESurfaceMissingException` | The stack runs the production image under the end-to-end environment | Build the image with `--target e2e` |
| A long-lived stack starts failing | A stale simulator health record, or the environment problem above | Restart the backend and simulator containers before blaming the suite |
| A green run that hides a real defect | Retries were enabled and the JUnit reporter recorded a test that passed on retry as a pass | Read the machine-readable run report |
| A frontend test passes alone and fails in the full run, or the reverse | Module-registry leakage between files in a worker | Run the full suite. Never diagnose from a filtered run |
