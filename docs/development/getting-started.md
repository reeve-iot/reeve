# Getting started

How to build, run and test Reeve from a checkout, and what a change has to pass before it is merged. The rules a
change must keep are in [constraints](../architecture/constraints.md), and the project layout is in
[backend projects](backend-projects.md).

## Prerequisites

The .NET 11 SDK, Node.js 26 and Docker with Compose. The Android head also needs the `maui-android` workload and
JDK 21. Everything restores from nuget.org and npmjs.com, so no package feed or token is needed.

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
| `backend/src/Reeve.Api.Contracts` | The DTOs shared across the backend and the mobile core and mirrored in the SPA; not published |
| `frontend/src` | `features/` (domain slices), `lib/` (HTTP, query, stores), `contracts/` (DTO mirrors), `test/` (fixtures, handlers, render helpers) |
| `mobile/Reeve.Mobile.Core` | Pure MVVM. No MAUI dependency, fully testable |
| `mobile/Reeve.Mobile` | MAUI UI bound to Core view models. Android |
| `services/` | The Matter bridge microservice and its wire-protocol contract |
| `deploy/` | Docker Compose stacks, Helm chart, operator scripts |
| `tools/` | Repository tooling: benchmarks, the roll harness, conformance generators |
| `docs/` | Architecture, operations, reference and development documentation |

`Reeve.slnx` references the backend, service, tool and test projects and the mobile core and test projects; the two Android workload projects under `mobile/` are built separately. There is no plugin source in this tree. Every
plugin, the shared blueprints, the shared widgets and the plugin index live in their own repositories under
[github.com/reeve-iot](https://github.com/reeve-iot) and release on their own cadence. Nothing here references them
and nothing in the build assumes they are checked out next to this repository.

## Running the stack

From `deploy/`, copy `.env.example` to `.env`, generate the secret files under `deploy/secrets/` (signing keys, the
database password and the initial admin password), and start the stack:

```bash
cd deploy && cp .env.example .env
./scripts/bootstrap-secrets.sh
docker compose up -d     # TimescaleDB, Redis, backend, frontend
```

The stack runs no plugin pool, so no native plugin runs yet. Once per database, create a pool in Settings > Plugins >
Pools, run its process with `docker-compose.plugin-pool.yml` ([plugin
pools](../operations/plugin-pools.md#run-it-beside-the-backends-compose-stack)), make it the default and assign the native
types the backend's start lists. A pool is a process of its own, so `dotnet run` needs the second command
below.

## Running the backend from source

From the repository root, the backend and its pool are two commands in two terminals. The `http` and `https` launch
profiles of `Reeve.Api` declare the pool `default` in `Managed:Pools`, make it the default and give it the token
`rpt_DEVELOPMENT_ONLY_POOL_TOKEN_NOT_A_SECRET_01`, which is no secret and is for the developer's own database only. The
`pool` launch profile of `Reeve.PluginHost` dials the backend at `http://localhost:5299` as `default` with the same
token. The pool's files directory has to be an absolute path that the pool may empty, so set it in the shell:

```bash
dotnet run --project backend/src/Reeve.Api
```

```bash
REEVE_POOL_FILES_DIR=<absolute-path-of-a-scratch-directory> \
    dotnet run --project backend/src/Reeve.PluginHost --launch-profile pool
```

Start the backend first; a pool started before it dials again with a growing delay until the backend answers. A pool
whose session was accepted and then ended, because the backend restarted or stopped, exits (0 after the backend asked it
to shut down, 4 after a lost session) and does not dial again: start it again by hand after every backend restart.
Nothing starts the pool for you, and `Reeve.PluginHost` refuses any argument.

The launch profile declares the pools of the run, so the panel refuses every pool write while it runs (creating,
deleting, assigning a type, making a pool the default). On every start the backend removes the pools of that database
that the profile does not declare, and refuses to start when such a pool holds an installed type: use a database of its
own. A native plugin type runs only in the pool it is assigned to, so add the type id under
`Managed__Pools__Pools__0__Types__0` of the first command. The profiles set the `Plugins:Pools:EgressProxy` section on
loopback with a port the system chooses, so a plugin that holds `http.outbound` reaches its proxy ([plugin
pools](../operations/plugin-pools.md#network-egress-of-a-pool)). The pool runs plugin code with the privileges of your
own user.

That stack runs plugin workloads on the Manual provider. To have the backend run them on your Docker daemon, add
`docker-compose.docker-workloads.yml` as [the Docker socket](../operations/deployment.md#the-docker-socket)
describes. [Deployment](../operations/deployment.md) and [configuration](../operations/configuration.md) describe
every setting.

Reeve runs no MQTT broker, so an MQTT plugin needs one you start yourself; it connects with its own client to the
address you enter, `localhost` included. A plugin's HTTP target or the core's own clients are different: an identity provider, registry mirror or webhook target on `localhost` needs its address listed.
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

An unfiltered `dotnet test Reeve.slnx` also runs the integration projects, which start TimescaleDB and Redis in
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
- Integration tests run against real containerised TimescaleDB and Redis through `WebApplicationFactory`. SQLite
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

## Writing a plugin

Plugins live in their own repositories and compile against the released SDK packages, never against a local project
reference. Start with the [plugin contribution kit](plugin-contribution-kit.md). The
[development CLI](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md) and [test kit](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md) are documented in the SDK repository, and
[plugin trust](../architecture/security/plugin-trust.md) explains what operators look for before they trust a
publisher.
