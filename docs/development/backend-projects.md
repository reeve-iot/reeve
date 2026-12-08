# Backend projects

The backend is a layered set of .NET projects under `backend/src/`. Two protocol libraries under
`services/adapter-protocol/` are shared with the out-of-process adapters. MSBuild targets in
`backend/Directory.Build.targets` enforce the layering: a project reference a layer has not declared fails that
project's build.

The workflow engine (`ReeveWorkflow.*`), the workload engine (`Reeve.Workloads.*`) and the cluster and locking
libraries (`Reeve.Cluster.*`, `Reeve.EntityFrameworkCore.AdvisoryLocks`) are NuGet packages built in their own
repositories. They are listed in `Directory.Packages.props` and are never referenced as projects.

## The projects

| Project | Owns | May reference | Notable contents |
| --- | --- | --- | --- |
| `Reeve.Contracts` | What a plugin can reach: the canonical device model, the device events and device types, and the DTOs the `IPluginHostServices` facades take and return, with the validation attributes they use. Published as an SDK package. | no project (package `ReeveWorkflow.Abstractions`) | `Devices/Canonical/`, `Validation/` |
| `Reeve.Api.Contracts` | The remaining DTOs on the wire between the backend and the SPA or the mobile app: REST request and response shapes, realtime event payloads, the workload and plugin-repository DTOs, serializer options. Same namespaces as `Reeve.Contracts`. Not published. | Contracts (packages `ReeveWorkflow.Abstractions`, `Reeve.Workloads.Abstractions`) | `Devices/`, `Cameras/`, `Automations/`, `Workloads/`, `Serialization/`, `Validation/` |
| `Reeve.Domain` | Entities, aggregate invariants, the permission catalog, the authorization policy evaluator. | Contracts, Api.Contracts | `Entities/`, `Authorization/`, `Permissions/`, `Alerts/`, `Workloads/` |
| `Reeve.Application` | Use cases: service interfaces, command and query objects, validation, per-feature exceptions, the audit-writer abstraction. | Domain, Contracts, Api.Contracts, PluginAbstractions, PluginPackaging | one folder per feature area, for example `Devices/`, `Automations/`, `Plugins/`, `Workloads/`, `Security/` |
| `Reeve.Infrastructure` | Every implementation: EF Core persistence and migrations, identity, the plugin host (including the launcher that starts pool processes over two anonymous pipes with an allowlisted environment, the endpoints that answer a pool's host calls, the SOCKS5 proxy that carries a pooled plugin's HTTP egress, and the proxies that stand in for plugins running in a pool), the workflow engine integration, object storage, cluster locks, health checks, telemetry writes. | Application, Domain, Contracts, Api.Contracts, PluginAbstractions, PluginAuthoring, Discovery.Contracts, the two protocol libraries, PluginHost.Protocol, PluginPackaging, Egress | `Persistence/`, `Migrations/`, `Plugins/`, `Automations/`, `Cluster/`, `Locks/`, `ObjectStorage/`, `HealthChecks/` |
| `Reeve.Api` | The HTTP and realtime entry point: controllers, hubs, authentication handlers, rate limiting, exception-to-ProblemDetails mapping, the cluster pipeline (`UseReeveCluster` runs first, after request logging, security headers and CORS) and its error writer in `ClusterHost/`, and the composition root. | Application, Infrastructure, Contracts, Api.Contracts, Discovery.Contracts | `Controllers/`, `Hubs/`, `Realtime/`, `RateLimiting/`, `ExceptionHandling/`, `Swagger/` |
| `Reeve.Api.E2E` | The end-to-end test surface: the anonymous `api/test` controller, the settable clock, the plugin release-asset fixture, and the module that registers them. Only the E2E image contains it; the host loads it under the `E2E` environment. | Api | none |
| `Reeve.PluginAbstractions` | The device plugin SDK: every interface, attribute and base type a plugin implements. The workflow block SDK is the `ReeveWorkflow.Abstractions` package. | Contracts, Adapters.Protocol | `Devices/`, `Discovery/`, `Configuration/`, `Cameras/`, `Actions/` |
| `Reeve.PluginAuthoring` | Helpers for plugin authors: inbound vendor-to-canonical value maps, unit converters, typed canonical-device builders, outbound command maps. | Contracts | `Inbound/`, `Commands/`, `Units/`, `Values/`, `Building/` |
| `Reeve.Discovery.Contracts` | Discovered-device records and provider and matcher types shared with out-of-process adapters. | nothing | none |
| `Reeve.Ble.Decoding` | Transport-agnostic BLE advertisement decoding: encrypted MiBeacon and unencrypted BTHome v2 payloads, a rotating-telemetry accumulator and a raw GAP parser. | nothing | none |
| `ContractsCodegen` (`backend/contracts-codegen`) | The generator that writes the frontend's Zod mirrors of the contract types into `frontend/src/contracts/generated/`. CI fails when the committed files differ from its output. | Contracts, Api.Contracts | `Areas/`, `Zod/` |
| `Reeve.Adapters.Protocol` | The wire protocol between the host and an out-of-process adapter. | nothing | `services/adapter-protocol/` |
| `Reeve.MatterBridge.Protocol` | The wire protocol between the host and the Matter bridge sidecar. Not published. | Adapters.Protocol, Contracts | `services/adapter-protocol/` |
| `Reeve.Adapters.Protocol.MockGateway` | Mock workload-gateway conformance fixtures for adapter and sidecar session clients, for plugin repositories' tests. | Adapters.Protocol | `services/adapter-protocol/` |
| `Reeve.Egress` | The outbound-HTTP code both the backend and the pool process load: the redirect handler (including the rule that keeps a GitLab request inside its project), recorded-path redaction, certificate pinning, the listed-root certificate check, the record of a rejected certificate, the cap of a request's HTTP version at HTTP/2 and TLS options without session resumption. | PluginAbstractions | none |
| `Reeve.PluginDeployment` | What a sidecar's deployment section and Reeve extension mean: the extension validator and model, the bootstrap variable set and gateway credential a sidecar receives, the gateway route, the `trustedCaCertificates` bundle format, the shipped provider descriptors, the deployment rule of the manifest reader, and the `deployment.schema.json` embedded from `schemas/`. Not published as a package. | Workloads packages | none |
| `Reeve.PluginObservation` | What a plugin's observer must satisfy: the rule that decides which frame kinds replicate (`ObservedFrameRule`, called by the host's observation engine as well) and the in-memory owner and follower simulation behind `reeve-plugindev observe replay`, with the recording host facade it hands the follower. The host's replication engine stays in Infrastructure. An SDK project; not published. | PluginAbstractions, PluginPackaging, Contracts, Adapters.Protocol | none |
| `Reeve.PluginPackaging` | The packaging contract of a plugin build, which `pack` writes and the host reads: the `declared` section (its records, strict reader and rules, and the factory and parts descriptors it carries), the build digest a signature covers, the builds reader, the target-framework reader, `SemVer` with `CompatibilityRange` and the manifest compatibility reader, the plugin type-id rule, the build selector (`PluginBuildSelector`), the host-token and WASM ABI rules, and the strict manifest reader (`PluginManifestReader`, which takes the caller's deployment rule as a delegate and asks it only to judge the `deployment` section). An SDK project; not published, and referenced by no plugin. | PluginAbstractions | `Declarations/` |
| `Reeve.PluginHost.Protocol` | The private wire protocol between the backend and a pool process: the frame codec, the messages, the handshake, the symmetric request session, and the records of the `plugin.*` and `host.*` targets, which carry plugin SDK types where those are plain data. | PluginAbstractions, PluginPackaging | `Frames/`, `Messages/`, `Handshake/`, `Session/`, `Plugins/` |
| `Reeve.PluginHost` | The pool process, an executable assembly: it says hello over two inherited pipes (started by the backend with four arguments) or over a WebSocket it dials (started with no argument and the variables `REEVE_POOL_ID`, `REEVE_POOL_URL` and one of `REEVE_POOL_TOKEN` and `REEVE_POOL_TOKEN_FILE`, and optionally `REEVE_POOL_FILES_DIR`; the connect mode), runs a session, answers `pool.ping` and `pool.shutdown`, and runs plugin instances and type scopes: it answers the `plugin.*` targets and gives each plugin a host-services facade whose members call the backend through the `host.*` targets, the ordered baseline calls (log, audit, device events, issues) on a lane per binding and every other call with `PoolOwners.Instance` or `PoolOwners.Type` as its owner and no lane (`Instances/`, `Types/`, `Facade/`), including the vended HTTP client that sends a pooled plugin's requests to the backend's proxy (`Egress/`), after loading the plugin assembly into a load context of its own (`Loading/`), and, in connect mode, fetching an offered plugin build into the pool's files directory (`Files/`; see [plugins](../architecture/plugins.md)). Exit codes: 0 after a shutdown request or a signal, 1 after an unexpected failure, 2 for bad arguments, handles that are not open pipes, invalid connect settings or a files directory that cannot be prepared, 3 when the host refuses the handshake (pipe mode only), 4 when the handshake or the session is lost. | Reeve.PluginHost.Protocol, Egress, PluginAbstractions | `Instances/`, `Types/`, `Facade/`, `Egress/`, `Loading/`, `Files/` |

The repository also holds projects outside the backend solution folders: `tools/Reeve.PluginDev` (the plugin
development CLI), the benchmark and conformance generator tools under `tools/`, the HelloWorld plugin under
`examples/` and the mobile projects under `mobile/`. `mobile/Reeve.Mobile` and `mobile/Reeve.MatterAndroid.Bindings`
are Android workload projects and are not part of `Reeve.slnx`; see [mobile.md](mobile.md).

## Layering rules

- Application never references Infrastructure. Dependencies point inward: Infrastructure implements Application's
  interfaces and is wired in Api's composition root. A use case that needs a new capability gets a new
  abstraction in Application, not a reference the other way.
- PluginAbstractions is a compatibility surface. It ships as a package that plugins compile against, so a
  signature change, including adding a member to a `record` (which changes the generated constructor), breaks
  every plugin binary built against the earlier shape. A public API analyzer tracks the surface; review each
  change against the existing plugins.
- Domain carries no persistence concerns. No EF Core attributes or annotations; mapping lives in
  Infrastructure's `Persistence/`.
- Plugins never see Application or Domain. The pool process, `Reeve.PluginHost`, loads native plugins into
  collectible assembly load contexts and hands them only PluginAbstractions and Contracts types.
- Vendor translation is a plugin concern. The host holds no vendor-protocol code; see
  [the constraints](../architecture/constraints.md).

## Notes

- Contracts is the vocabulary plugins share with the host: the canonical device model, the device events and the DTOs
  the plugin host facades exchange. Api.Contracts is the vocabulary of the other three consumers, the backend, the web
  SPA (`frontend/src/contracts/`, TypeScript generated by `backend/contracts-codegen` from both) and the mobile app
  (a project reference). A breaking change to a Contracts type touches all four consumers and every plugin; one to an
  Api.Contracts type touches the first three.
- Domain references Contracts and Api.Contracts. It reads contract enums and value types so that a canonical
  capability has one spelling. It takes no dependency on EF Core, ASP.NET or any database provider.
- Eight projects ship as packages: Contracts, PluginAbstractions, PluginAuthoring, Discovery.Contracts,
  Ble.Decoding, Adapters.Protocol, Adapters.Protocol.MockGateway and the `Reeve.PluginDev` tool.
  `Reeve.MatterBridge.Protocol` is the host's wire contract with the Matter bridge sidecar and is not published.
  The list is the set the release workflow packs (`.github/workflows/release.yml`).
- `Reeve.Ble.Decoding` is a standalone package. The backend does not reference it; the ESPHome and Bluetooth plugins do.
- PluginAuthoring is a convenience, not a trust boundary. The host validates everything a plugin produces
  regardless of which helper built it.
- Infrastructure references `services/adapter-protocol/` directly rather than through a package, so a protocol
  change is compiled against the host in the same build.
- Api's `Controllers/` is grouped by feature, not versioned by folder. Device routes live under `api/devices/*`.
  A shared `ReeveControllerBase` carries the common pieces, and unmatched or bodiless error responses are
  normalised to `application/problem+json` with a trace id.
- The test-support controller under `api/test` lives in `Reeve.Api.E2E`, which only the E2E image carries. See
  [e2e-testing.md](e2e-testing.md#running-the-end-to-end-suite).

## Test projects

| Project | Tier | Needs |
| --- | --- | --- |
| `Reeve.Domain.Tests`, `Reeve.Application.Tests`, `Reeve.Api.Tests`, `Reeve.Api.E2E.Tests`, `Reeve.Infrastructure.Tests`, `Reeve.Ble.Decoding.Tests`, `ContractsCodegen.Tests`, `Reeve.PluginAuthoring.Tests`, `Reeve.Adapters.Protocol.Tests`, `Reeve.MatterBridge.Protocol.Tests`, `Reeve.PluginDev.Tests`, `Reeve.PluginHost.Protocol.Tests`, `Reeve.PluginPackaging.Tests`, `Reeve.PluginDeployment.Tests`, `Reeve.PluginHost.Tests` | unit | nothing external; parts run on the in-memory persistence provider |
| `Reeve.Adapters.Protocol.ReflectionFree.Tests` | unit | nothing external; runs with System.Text.Json reflection turned off, as a trimmed or NativeAOT adapter does |
| `Reeve.Api.IntegrationTests` | integration | containerised PostgreSQL/TimescaleDB and Redis (Docker). The `ClusterAcceptance` collection runs three replicas against one database to exercise failover, rolling restarts and cross-replica requests |
| `Reeve.Infrastructure.IntegrationTests` | integration | a throwaway database per test with the real migration applied (Docker) |
| `Reeve.PluginDev.IntegrationTests` | integration | Docker |

`backend/tests/Fixtures/` holds small plugin projects that the plugin-host tests load. `Reeve.TestInfrastructure`
is the shared test harness.

Run the cluster acceptance tests alone with `--filter FullyQualifiedName~Reeve.Api.IntegrationTests.ClusterAcceptance.`.
Each acceptance scenario carries a `History` trait, for example `--filter History=Failover`.

The unit-test job and each integration job pass `--blame-hang-timeout 300s --blame-hang-dump-type none`: a test that
hangs fails the run after five minutes and aborts the rest of its assembly.

The unit-test job arms the runtime's crash report for every process of its test step, and writes no dump file. When one
of them crashes (a fault in native code, an abort, `Environment.FailFast` or an unhandled managed exception), the failed
job uploads that process's `*.crashreport.json` as the artifact `unit-crash-reports-<arch>`, kept for 7 days. The
process can be the test executable, a pool host or a build node, and the file name carries its pid. A process that is
killed with SIGKILL (the out-of-memory killer, the hang timeout of `--blame-hang-timeout`) or that exits normally leaves
no report, and the artifact is absent when none exists. The report lists every thread's managed and native frames and
marks the crashed thread. The first frames of that thread belong to the runtime's own crash handling; read the frames
below them for the fault site. Native frames carry a module and an offset: resolve those of the runtime's modules against
the runtime build in the report's `configuration.version`, and those of another library against the runner image or package
that library comes from.

CI runs `Reeve.Api.IntegrationTests` as five parallel jobs, each with its own database and Redis, split by
`--filter` on the start of the test's full name: two jobs share the `ClusterAcceptance` classes, two take the
other classes whose names after `Reeve.Api.IntegrationTests.` start with A, M or P, and with B, H or W, and the last
runs every test the others do not name. A new class therefore always runs somewhere. No job should run much over 20
minutes; when one does, move a prefix from its filter to another job's and keep the last job's exclusions in step.
The `integration` job in `.github/workflows/ci.yml` holds the filters, and each job uploads its JUnit report as
`test-results-api-<shard>-amd64`.

A model-shape change compiles and passes the unit tier while breaking the real database; only the integration
tiers verify it. See the [testing rules](e2e-testing.md#testing-rules).

## Analyzer configuration

Analyzer severities come from two files, neither of which sets `TreatWarningsAsErrors`.

- `ConfigureAwait`: CA2007 is off for applications and a warning in the packages a plugin or workload compiles
  against. A project opts in with `<ReevePublishedLibrary>true</ReevePublishedLibrary>`, which makes
  `Directory.Build.targets` add `tools/analyzers/published-library.globalconfig`. Every project the release
  workflow packs as a library declares it; `tools/Reeve.PluginDev` is an executable tool and does not. A new
  published library declares the property in its project file.
- Test code: the root `.editorconfig` switches off the rules whose findings are noise in tests (CA1861, CA1859,
  CA2027, CA2012, CA1869, CA2241, CA2219, xUnit1042, xUnit1044 and xUnit1045) for the test projects under
  `backend/tests/`, `backend/contracts-codegen.Tests/`, `backend/src/Reeve.Api.E2E/`, `mobile/`, `services/`,
  `tools/` and `examples/`. Production code keeps every rule. A new test project outside those folders is added
  to the section's glob.

## Database migrations

EF Core migrations for the host live in `backend/src/Reeve.Infrastructure/Migrations/`, together with the model
snapshot. Scaffold them with the pinned tool (`dotnet tool restore`, then `dotnet ef`), never a global `dotnet-ef`
of another major version. The snapshot names the last migration (`LastMigrationId`), so two branches that each add
one conflict on that line: drop yours and its Designer, take the other branch's snapshot and scaffold yours again.

The workflow, workload and cluster libraries own their own migration histories. The boot order is the cluster
runner, the workflow library's migrator, the host's chain, then workloads.

The directory holds the host's migration chain, applied at boot. A few operations of the first migration,
`InitialSchema`, are written by hand because EF Core cannot express them, and a regeneration must keep them: the unique `lower()` indexes on
`plugin_installations`, `plugin_auto_update_subscriptions` and `rooms`, the retention policy on the
`device_telemetry_hourly` aggregate, the two foreign keys into `automation.workflows`, the two journal indexes on
the workflow library's execution tables, and the `dashboards.view` grant to the Household Member role. Every column
default is declared in the model, so a regeneration keeps them.

### Raw SQL in a migration

The idempotent-script generator wraps every `migrationBuilder.Sql()` body in a PL/pgSQL block, where a bare
`SELECT` is illegal. The TimescaleDB provider compensates by rewriting any line whose first token is `SELECT ` to
`PERFORM`, unless the body starts with `CREATE`, `ALTER` or `DROP`. Neither step parses SQL, so:

- a `SELECT` that belongs to a larger statement (an `INSERT ... SELECT`, a CTE, a subquery) must not start its own
  line;
- a standalone `SELECT some_function(...)` must not share a `Sql()` body with leading DDL.

The idempotent-script test checks both.

### Builds in a rolling window

A migration that drops, renames or tightens something the previous build reads is a contract step. It carries a
`// CONTRACT (expand X.Y.Z)` comment, and its release raises `ReeveRollFrom` above that core version. See
[the overlap rule](../architecture/constraints.md#a-change-is-measured-against-every-build-in-the-window).

## Workflow context tooling

`dotnet ef --context WorkflowDbContext` with the Api startup project needs a reachable Redis, and the error of a
non-migrating boot can name Redis before the database.
