# Getting started

This page takes you from a checkout to a running Reeve, and from there to a pull request that is ready to merge. The
rules a change must keep are in [constraints](../architecture/constraints.md), and the project layout is in
[backend projects](backend-projects.md). To write a plugin you don't have to change this repository at all: go to
[your first plugin](plugin-contribution-kit.md).

## Prerequisites

The .NET 11 SDK, Node.js 26 and Docker with Compose. The Android head also needs the `maui-android` workload and
JDK 21. The tests of the plugin host need a C compiler and the static C library on Linux, and the
[tests of native plugins](backend-projects.md#tests-of-native-plugins) a few tools more. Everything restores from nuget.org and npmjs.com, so no package feed or token is needed.

Every project targets `net11.0` only (the properties in the root `Directory.Build.props`) and compiles with runtime
async. The plugin SDK packages come from [the SDK repository](https://github.com/reeve-iot/reeve-sdk) at the one
version in `ReeveSdkVersion`.

## Repository shape

| Path | Contains |
|---|---|
| `backend/src/Reeve.Domain` | Entities, the permission catalogue, business rules |
| `backend/src/Reeve.Application` | Use cases and interfaces. No infrastructure |
| `backend/src/Reeve.Infrastructure` | EF Core over TimescaleDB, MQTT, authentication, plugin host, workflow engine |
| `backend/src/Reeve.Api` | Controllers, SignalR hubs, composition root |
| `backend/src/Reeve.PluginHost`, `.Runtime`, `.Native` | The pool process, the code that runs a plugin, and the library a native plugin links |
| `backend/native/launch` | The launcher that starts a native plugin, in C |
| `backend/src/Reeve.Api.Contracts` | The DTOs shared across the backend and the mobile core and mirrored in the SPA; not published |
| `frontend/src` | `features/` (domain slices), `lib/` (HTTP, query, stores), `contracts/` (DTO mirrors), `test/` (fixtures, handlers, render helpers) |
| `mobile/Reeve.Mobile.Core` | Pure MVVM. No MAUI dependency, fully testable |
| `mobile/Reeve.Mobile` | MAUI UI bound to Core view models. Android |
| `services/` | The Matter bridge microservice and its wire-protocol contract |
| `deploy/` | Docker Compose stacks, Helm chart, operator scripts |
| `tools/` | Repository tooling: benchmarks, conformance generators |
| `docs/` | Architecture, operations, reference and development documentation |

`Reeve.slnx` references the backend, service, tool and test projects and the mobile core and test projects; the two Android workload projects under `mobile/` are built separately.

Every plugin, the shared blueprints, the shared widgets and the plugin index live in their own repositories under
[github.com/reeve-iot](https://github.com/reeve-iot) and release on their own cadence. Nothing here references them, so
one checkout is all you need to build Reeve.

## Running the stack

The stack runs published images. `docker-compose.build.yml` builds the backend and the frontend from the checkout instead,
under the tag that `REEVE_VERSION` names:

```bash
cd deploy && cp .env.example .env
echo "REEVE_VERSION=local" >> .env
echo "COMPOSE_FILE=docker-compose.yml:docker-compose.build.yml:docker-compose.docker-workloads.yml" >> .env
./scripts/setup.sh              # the secret files and the Docker socket's group
docker compose up -d --build    # TimescaleDB, backend, frontend
```

Plugins run in a plugin pool, which you add once the stack is up. A pool is a Reeve application that the workload
provider runs ([plugin pools](../operations/plugin-pools.md)), and it should run the backend's own build, so a
development stack deploys a pool built from the same checkout:

1. Build the pool image from the checkout the backend was built from and push it to a registry your Docker daemon
   pulls from, such as a `registry:2` container on the host. Run this from the repository root, which is the build
   context:

   ```bash
   docker run -d --name reeve-dev-registry -p 127.0.0.1:5050:5000 registry:2
   docker build --target plugin-pool -f backend/Dockerfile -t localhost:5050/reeve-plugin-pool:dev .
   docker push localhost:5050/reeve-plugin-pool:dev
   ```

2. Point the backend at it with `Workloads__ProductImages__Components__plugin-pool__Ref=localhost:5050/reeve-plugin-pool`
   and `Workloads__ProductImages__Components__plugin-pool__Digest=<the digest the push printed>` in a Compose override
   of the backend's environment, or with `Workloads__ProductImages__Components__plugin-pool__Tag=dev`
   ([workloads configuration](../operations/workloads-configuration.md)).
3. In Extensions > Plugins > Pools deploy a pool, make it the default and assign the plugin types the backend's start
   lists.

Rebuild and push the pool image whenever you rebuild the backend: a pool of another build is served, calls between the
two builds may fail, and the pool is named in an alert after 10 minutes.

## Running the backend from source

The backend needs the application database only. It keeps the cluster store (the plugin pools' clusters, and the membership and reminders of the backend cluster) in the schema `cluster` of that
database and creates the schema itself, so the role of `ConnectionStrings:PrimaryDatabase` needs `CREATE` on the
database (its owner has it). Set `ConnectionStrings:ClusterStore` to put the store in another database.

```bash
dotnet run --project backend/src/Reeve.Api
```

The `http` and `https` launch profiles of `Reeve.Api` listen on loopback and set the `Plugins:Pools:EgressProxy`
section on loopback with a port the system chooses. A pool container cannot reach a loopback address, so to run plugins
with `dotnet run`, give the backend an address that a pool deployed by the Docker provider reaches:

- Run the backend without its launch profile, whose values would override the environment, and bind it to loopback
  and to an address the containers reach, such as the Docker bridge address of the host (the gateway of the provider's
  network, `<bridge address>`), with the egress proxy on that address:

  ```bash
  ASPNETCORE_ENVIRONMENT=Development REPLICA_ID=reeve-dev \
  ASPNETCORE_URLS="http://localhost:5299;http://<bridge address>:5299" \
  Plugins__Pools__EgressProxy__ListenAddress=<bridge address> \
  Plugins__Pools__EgressProxy__Port=1080 \
  Plugins__Pools__EgressProxy__AdvertisedHost=<bridge address> \
      dotnet run --project backend/src/Reeve.Api --no-launch-profile
  ```

- Set the Docker provider's gateway URL to `ws://<bridge address>:5299`, then deploy the pool as above, from an image
  built from the same checkout. The web app and `reeve-plugindev watch` keep using `http://localhost:5299`.

The simplest road to plugins is the Compose stack above, with the backend in its container.

[Deployment](../operations/deployment.md) and [configuration](../operations/configuration.md) describe every setting.

An MQTT plugin needs a broker, which you start yourself. The plugin connects with its own client to the address you enter,
`localhost` included.
A plugin's HTTP target and the core's own clients follow another rule: an identity provider, registry mirror or webhook
target on `localhost` needs its address listed.
The `deploy/test-broker` image is the broker fixture the test stacks use.

## Build

```bash
dotnet build Reeve.slnx                                                   # backend, services and mobile core
dotnet build mobile/Reeve.Mobile/Reeve.Mobile.csproj -f net11.0-android   # the Android head (optional)
cd frontend && npm ci && npm run build                                    # the SPA (tsc -b && vite build)
```

For frontend development, `npm run dev` starts the Vite dev server. Image builds are in
[image builds](image-builds.md).

## Test

Backend, from the repository root:

```bash
dotnet test Reeve.slnx --filter "FullyQualifiedName!~IntegrationTests"      # unit tiers
dotnet test Reeve.slnx --filter "FullyQualifiedName~SomeTest"               # one test or class
dotnet test Reeve.slnx --filter "FullyQualifiedName!~IntegrationTests" \
  --settings backend/tests/coverage.runsettings --collect:"XPlat Code Coverage"
```

An unfiltered `dotnet test Reeve.slnx` also runs the integration projects, which start TimescaleDB in
containers. CI runs them on every pull request and every push to `main` or a `release/` branch that touches the backend, so run
locally only the one or two integration classes your change touches.

Frontend, from `frontend/`:

```bash
npm test             # vitest, single pass
npm run test:watch
npm run lint
npm run typecheck    # tsc -b, the same check the build runs
```

Mobile: `dotnet test mobile/Reeve.Mobile.Tests`. Tests on a device are in [mobile development](mobile.md).

End to end: Playwright against a real containerised stack, described in [end-to-end testing](e2e-testing.md).

### Writing tests

- Assert behaviour: that a call returns, refuses, routes or converges. A test that compares a constant with its own
  literal fails only when someone edits the constant, so assert the relation the value exists for instead.
- Do not read source or project files and match them against a pattern. Express a constraint where it is enforced:
  a build property, an analyzer or a lint rule. The layering rules are in `backend/Directory.Build.targets` and the
  colour and scheme-awareness rules in `frontend/eslint.config.js`.
- A test that asserts a refusal names the specific failure. A test that accepts any error also passes when the code
  breaks in an unrelated way.

### Backend test conventions

- xUnit v3 with AwesomeAssertions and NSubstitute.
- Integration tests run against real containerised TimescaleDB through `WebApplicationFactory`. SQLite
  is never used in any test, and an in-memory substitute for the database is not an integration test.
- The EF InMemory provider is allowed only where the database does not matter to the behaviour under test, such as a
  constructor that needs a context the code path never queries. InMemory evaluates LINQ in C# and ignores
  transactions, foreign keys and column types, so a green InMemory test proves nothing about the SQL. If the
  behaviour is the query itself, the test belongs to the matching `*.IntegrationTests` project. A context that only
  has to exist can be built on `UseNpgsql` with a connection string it never opens.
- Performance-bound tests are opt-in. A test whose pass depends on machine speed carries `[PerformanceFact]`
  and is skipped unless `REEVE_RUN_PERFORMANCE_TESTS=1`. CI never runs them. Run them locally
  before a change that could affect one, for example
  `REEVE_RUN_PERFORMANCE_TESTS=1 dotnet test Reeve.slnx --filter "FullyQualifiedName~Latency"`.
- `Reeve.Infrastructure.Tests` runs its classes in parallel. A class that reads or changes process-wide state (GC
  counters, a static registry) joins a named non-parallel collection that states why, such as
  `ProcessGcStateCollection`. A failure only a parallel run shows is a test defect, never a reason to serialise the
  assembly.
- An allocation test goes through `backend/tests/Shared/ThreadAllocations.cs`: one unmeasured pass of the delegate,
  then the minimum of three measurement windows of the thread-local allocation counter. A path that allocates once
  per call still fails, and the assertion stays exactly zero.
- Every test project under `backend/` and `tools/` gets a private temporary directory, set up by
  `backend/tests/Shared/TestTempRoot.cs` and removed when the test process exits. `Path.GetTempPath()` and child
  processes write inside it, so a test needs no `Dispose` for hygiene and does not hard-code `/tmp`.
- Changing a database statement is judged by evidence in the pull request, not by a test. `tools/sql-plan-compare/`
  compares the plans of an old and a new statement on a local copy of a database dump you supply (`build-dataset.sh`
  rebuilds it), and `backend/tests/Shared/RoundTripCounter.cs` and `HotPathComparison.cs` count round trips and compare
  client-side time and allocations.

### Frontend and mobile test conventions

Frontend: Vitest with Testing Library. API calls are mocked with MSW. Use the shared `render` wrapper so every
provider is present. Mobile: see [mobile development](mobile.md#build-and-test).

## Coding conventions

- **Backend (.NET 11).** `Nullable` and `ImplicitUsings` are on. Configuration goes through the options pattern.
  Custom exceptions are grouped per feature in `*Exceptions.cs`. Migrations are described in
  [backend projects](backend-projects.md#database-migrations).
- **Frontend (TypeScript).** `strict: true`, plus `noUnusedLocals`, `noUnusedParameters` and
  `noUncheckedSideEffectImports`. ESLint runs `typescript-eslint` recommended plus the React hooks and React refresh
  plugins. `.ts` and `.tsx` only, with no `.js` under `src/`. Feature code lives in `src/features/`, shared code in
  `src/lib/` and DTO mirrors in `src/contracts/`. See [frontend](frontend.md).
- **Mobile.** `Reeve.Mobile.Core` stays free of MAUI types so it is testable on any host.
- **Placeholders, not real hosts.** A fixture that needs a name uses `registry.example`, `example.com` or
  `octocat/...`. The product's own identifiers (the seeded index host, the OCI registry and the
  Android application id) stay.

## Commits and pull requests

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/): `type(scope): description`.
Types are `feat`, `fix`, `refactor`, `test`, `docs`, `chore`, `style` and `perf`. Scopes are `backend`, `frontend`,
`mobile`, `plugin`, `docs` and `ci`. The first line stays under 72 characters, in the imperative mood. A breaking
change carries `BREAKING CHANGE:` in the footer.

Open a pull request against `main` when the branch is ready to merge: the implementation is finished, and the tests
pass. Rebase onto the newest `main` first. CI (`.github/workflows/ci.yml`) builds the solution and runs the unit,
integration, end-to-end, frontend, Matter bridge, chart and Compose checks, each job only when the pull request changes
a path it depends on. Update the documentation the change affects: new behaviour in
[requirements](../reference/requirements.md), a hard rule in [constraints](../architecture/constraints.md), component
detail on the matching [reference](../reference/README.md) page, an operator procedure under
[operations](../operations/README.md).

The same workflow can be started by hand on any branch. `gh workflow run ci.yml --ref <branch> -f areas=backend,helm`
runs only the named areas, without the SonarQube Cloud analysis, and a wrong name fails with the list of areas; without
`areas` every job runs except the [failure suite](e2e-testing.md), which starts only as `-f areas=failure`. Add
`-f arm64=false` to leave out the arm64 jobs.

## Writing a plugin

With a plugin you add something of your own to Reeve, such as a device it doesn't know yet or a new block for the
automation editor. It lives in your own repository, compiles against the released SDK packages (never against a local
project reference) and is released whenever you decide.

[Your first plugin](plugin-contribution-kit.md) starts from a template and ends with a published release. The
[development CLI](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md) and the
[test kit](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md) are documented in the SDK
repository, and [plugin trust](../architecture/security/plugin-trust.md) explains what operators look for before they
trust a publisher.
