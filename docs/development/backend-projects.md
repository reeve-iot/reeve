# Backend projects

The backend is a layered set of .NET projects under `backend/src/`. The plugin SDK is not part
of it: it is released from [its own repository](https://github.com/reeve-iot/reeve-sdk) and reaches the backend as
NuGet packages at the one version in `ReeveSdkVersion`. MSBuild targets in
`backend/Directory.Build.targets` enforce the layering: a project reference a layer has not declared fails that
project's build.

The workflow engine (`ReeveWorkflow.*`), the workload engine (`Reeve.Workloads.*`) and the locking
library (`Reeve.EntityFrameworkCore.AdvisoryLocks`) are NuGet packages built in their own
repositories. They are listed in `Directory.Packages.props` and are never referenced as projects.

## The projects

The SDK packages the backend takes are `Reeve.Contracts` (the canonical device model, the device events and the records
the plugin facades exchange), `Reeve.PluginAbstractions` (every interface, attribute and base type a plugin
implements), `Reeve.PluginAuthoring`, `Reeve.Adapters.Protocol`, `Reeve.Discovery.Contracts`, `Reeve.PluginPackaging`
(the packaging contract: the manifest reader, the build digest and signature payload, `SemVer`, `SdkCompatibility` and
`PluginBuildSelector`), `Reeve.PluginDeployment` and `Reeve.PluginObservation`. The table lists what this repository
builds.

| Project | Owns | May reference | Notable contents |
| --- | --- | --- | --- |
| `Reeve.Api.Contracts` | The DTOs on the wire between the backend and the SPA or the mobile app: REST request and response shapes, realtime event payloads, the workload and plugin-repository DTOs, serializer options. Same namespaces as the SDK's `Reeve.Contracts`. Not published. | the SDK `Reeve.Contracts` package (packages `ReeveWorkflow.Abstractions`, `Reeve.Workloads.Abstractions`) | `Devices/`, `Cameras/`, `Automations/`, `Workloads/`, `Serialization/`, `Validation/` |
| `Reeve.Domain` | Entities, aggregate invariants, the permission catalog, the authorization policy evaluator. | the SDK `Reeve.Contracts` package, Api.Contracts | `Entities/`, `Authorization/`, `Permissions/`, `Alerts/`, `Workloads/`, `Serialization/` |
| `Reeve.Application` | Use cases: service interfaces, command and query objects, validation, per-feature exceptions, the audit-writer abstraction. | Domain, the SDK packages, Api.Contracts | one folder per feature area, for example `Devices/`, `Automations/`, `Plugins/`, `Workloads/`, `Security/`, and `Serialization/` for the generated JSON contexts |
| `Reeve.Infrastructure` | Every implementation: EF Core persistence and migrations, identity, the plugin host (including the pool clients and the registry that connect the replicas to the pool clusters, the endpoints that answer a pool's host calls, the SOCKS5 proxy that carries a pooled plugin's HTTP egress, and the proxies that stand in for plugins running in a pool), the silo of the backend cluster and its bridge to the application's services (`BackendCluster/`; see [the backend cluster](../architecture/cluster.md#the-backend-cluster)), the workflow engine integration, object storage, cluster locks, health checks, telemetry writes. | Application, Domain, Api.Contracts, PluginHost.Protocol, PluginHost.Grains, Egress, the SDK packages | `Persistence/`, `Migrations/`, `Plugins/`, `BackendCluster/`, `Automations/`, `Cluster/`, `Locks/`, `ObjectStorage/`, `HealthChecks/` |
| `Reeve.Api` | The HTTP and realtime entry point: controllers, hubs, authentication handlers, rate limiting, exception-to-ProblemDetails mapping, the request pipeline (`UseReevePipeline` in `Registration/`), and the composition root. | Application, Infrastructure, Api.Contracts, the SDK packages | `Controllers/`, `Hubs/`, `Realtime/`, `RateLimiting/`, `ExceptionHandling/`, `Swagger/` |
| `Reeve.Api.E2E` | The end-to-end test surface: the anonymous `api/test` controller, the settable clock, the plugin release-asset fixture, and the module that registers them. Only the E2E image contains it; the host loads it under the `E2E` environment. | Api | none |
| `ContractsCodegen` (`backend/contracts-codegen`) | The generator that writes the frontend's Zod mirrors of the contract types, and the alert fix routes, into `frontend/src/contracts/generated/`. CI fails when the committed files differ from its output. | the SDK `Reeve.Contracts` package, Api.Contracts, Domain | `Areas/`, `Zod/` |
| `Reeve.MatterBridge.Protocol` | The wire protocol between the host and the Matter bridge sidecar. Not published. | the SDK `Reeve.Adapters.Protocol` and `Reeve.Contracts` packages | `services/adapter-protocol/` |
| `Reeve.Egress` | The outbound-HTTP code both the backend and the pool process load: the redirect handler (including the rule that keeps a GitLab request inside its project), recorded-path redaction, certificate pinning, the listed-root certificate check, the record of a rejected certificate, the cap of a request's HTTP version at HTTP/2 and TLS options without session resumption. | the SDK `Reeve.PluginAbstractions` package | `Serialization/` |
| `Reeve.PluginHost.Protocol` | The private protocol between the backend and a pool process: the envelope (the dispatcher that runs a call against a handler registry and the gate that bounds the calls a caller has outstanding), the build identity, the deadlines and payload limits, the device state feed queue, and the records of the `plugin.*` and `host.*` targets, which carry plugin SDK types where those are plain data. | the SDK `Reeve.PluginAbstractions` and `Reeve.PluginPackaging` packages | `Messages/`, `Session/`, `Feeds/`, `Plugins/` |
| `Reeve.PluginHost.Runtime` | What runs a plugin, shared by the pool process and the library of a native plugin: the host-services facade, instances and type scopes, feeds, cameras, storage, metrics, the vended HTTP client, and the link that carries envelope calls over a socket. Compiles ahead of time (`IsAotCompatible`). | PluginHost.Protocol, Egress, the SDK `Reeve.PluginAbstractions` and `Reeve.PluginPackaging` packages | `Facade/`, `Instances/`, `Types/`, `Feeds/`, `Egress/`, `Link/`, `Storage/`, `Metrics/` |
| `Reeve.PluginHost.Native` | The library `libreeve.so.1` that a native plugin links, published with NativeAOT: the functions of the SDK's `reeve.h`, and the operations that turn a plugin's JSON into the calls of the runtime and back. Only the pool image contains it. | PluginHost.Runtime, the SDK `Reeve.PluginNative` package | `Exports.cs`, `Operations/` |
| `Reeve.PluginHost` | The pool process, an executable assembly: it runs one Orleans silo of the pool's cluster (`Cluster/`; see [the pool's silo](../architecture/plugins.md#the-pools-silo)); it starts with no argument and the variables `REEVE_POOL_ID`, `REEVE_POOL_URL`, `REEVE_POOL_FILES_DIR`, `REEVE_POOL_SILO_PORT`, `REEVE_POOL_GATEWAY_PORT` and one of `REEVE_POOL_TOKEN` and `REEVE_POOL_TOKEN_FILE`, which the `plugin-pool` application sets on its workload, and refuses any argument and a start without them. It runs plugin instances and type scopes: it answers the `plugin.*` targets and gives each plugin a host-services facade whose members call the backend through the `host.*` targets, the ordered baseline calls (log, audit, device events, issues) on a lane per binding and every other call with `PoolOwners.Instance` or `PoolOwners.Type` as its owner and no lane (in `Reeve.PluginHost.Runtime`), including the vended HTTP client that sends a pooled plugin's requests to the backend's proxy, after loading the plugin assembly into a load context of its own (`Loading/`) or starting the program of a native plugin (`NativePlugins/`), and fetching an offered plugin build into the pool's files directory (`Files/`; see [plugins](../architecture/plugins.md)). Exit codes: 0 after a signal, 1 after an unexpected failure, 2 for an argument, missing or invalid connect settings, a files directory that cannot be prepared or no address to advertise for the silo, 5 when the backend answered 401 to a call of the pool cluster's store. A call the backend does not answer is retried and ends the process with no exit code of its own. | PluginHost.Runtime, PluginHost.Protocol, PluginHost.Grains, Egress, the SDK `Reeve.PluginAbstractions` and `Reeve.PluginPackaging` packages | `Cluster/`, `Supervision/`, `Lifecycle/`, `Envelope/`, `Loading/`, `Files/`, `NativePlugins/` |

The repository also holds projects outside the backend solution folders: the benchmark and conformance generator tools
under `tools/` and the mobile projects under `mobile/`. `mobile/Reeve.Mobile` and `mobile/Reeve.MatterAndroid.Bindings`
are Android workload projects and are not part of `Reeve.slnx`; see [mobile.md](mobile.md).

## Layering rules

- Application never references Infrastructure. Dependencies point inward: Infrastructure implements Application's
  interfaces and is wired in Api's composition root. A use case that needs a new capability gets a new
  abstraction in Application, not a reference the other way.
- PluginAbstractions is a compatibility surface owned by the SDK repository. It ships as a package that plugins
  compile against, so the backend never changes it: a change to it is an SDK release, under the growth rules in
  [the SDK's constraints](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/architecture/constraints.md), and the
  backend adopts it by raising `ReeveSdkVersion`.
- Domain carries no persistence concerns. No EF Core attributes or annotations; mapping lives in
  Infrastructure's `Persistence/`.
- Plugins never see Application or Domain. The pool process, `Reeve.PluginHost`, loads .NET plugins into
  collectible assembly load contexts and hands them only PluginAbstractions and Contracts types, and starts native
  plugins as processes that reach it only through `libreeve.so.1`.
- Vendor translation is a plugin concern. The host holds no vendor-protocol code; see
  [the constraints](../architecture/constraints.md).

## Notes

- The SDK's Contracts is the vocabulary plugins share with the host: the canonical device model, the device events and the records
  the plugin host facades exchange. Api.Contracts is the vocabulary of the other three consumers, the backend, the web
  SPA (`frontend/src/contracts/`, TypeScript generated by `backend/contracts-codegen` from both) and the mobile app
  (a project reference). A change to a Contracts type is an SDK release and reaches every plugin; one to an Api.Contracts type touches the
  first three consumers only.
- Domain references the SDK's Contracts and Api.Contracts. It reads contract enums and value types so that a canonical
  capability has one spelling. It takes no dependency on EF Core, ASP.NET or any database provider.
- No project of this repository ships as a package for plugins. The SDK packages come from the SDK repository, and
  `Reeve.MatterBridge.Protocol` is the host's wire contract with the Matter bridge sidecar and is not published.
- PluginAuthoring is a convenience, not a trust boundary. The host validates everything a plugin produces
  regardless of which helper built it.
- A record the host adds for the SPA goes in Api.Contracts, never in the SDK's Contracts package.
- Api's `Controllers/` is grouped by feature, not versioned by folder. Device routes live under `api/devices/*`.
  A shared `ReeveControllerBase` carries the common pieces, and unmatched or bodiless error responses are
  normalised to `application/problem+json` with a trace id. A problem response a controller builds gets the request
  path and the trace id from one result filter (`ProblemDetailsRequestContextFilter`).
- A service of `Reeve.Infrastructure` is registered in the file of its area,
  `DependencyInjection/Areas/<Area>Registration.cs`, each a part of the same partial class. `AddInfrastructure` holds
  only the ordered list of calls into the areas, and that order decides which registration wins and in which order the
  hosted services start. A registration that belongs to the HTTP and realtime entry point goes into
  `backend/src/Reeve.Api/Registration/`, and `Program.cs` keeps only the visible order of the start.
- The test-support controller under `api/test` lives in `Reeve.Api.E2E`, which only the E2E image carries. See
  [e2e-testing.md](e2e-testing.md#running-the-end-to-end-suite).

## Configuration binding

`Reeve.Infrastructure` and `Reeve.Api` set `EnableConfigurationBindingGenerator`, so every call that binds
configuration (`Bind`, `Get<T>`, `GetValue<T>`, `Configure<T>`) is compiled into generated code rather than resolved by
reflection. The host is prepared for NativeAOT this way, and a configuration value reaches an options type the same
way on both runtimes. `Reeve.Api` is published for the JIT runtime, because it hosts the silo of the backend cluster and
Orleans does not support NativeAOT; the code that does not depend on Orleans stays ready for it. Rules that keep it that
way:

- An options type has settable properties (`{ get; set; }`). The generator skips an `init`-only property without a
  diagnostic, which leaves it at its default whatever the configuration says. A property whose accessor validates the
  value declares that in `set`.
- A call the generator cannot see, such as `Get<T>()` on a type parameter, reports SYSLIB1104. A generic helper takes the
  concrete binder from its caller (`ManagedFeatureBinding` takes `bind`).
- Annotation rules are checked by a generated validator, never by `ValidateDataAnnotations()`: declare
  `[OptionsValidator] public sealed partial class XAnnotationsValidator : IValidateOptions<X>;` beside the options type
  and register it with `ValidateAnnotations<X, XAnnotationsValidator>(X.SectionName)`. A nested options object needs
  `[ValidateObjectMembers(typeof(...))]`, which SYSLIB1212 asks for. The generated attributes ignore a custom
  `ErrorMessage` on `[Range]`, so a rule with its own wording is an `.Validate(predicate, message)` instead.
- A failure reads `Section:Member: The field Member must be between 1 and 365.`. The generated validator uses the
  framework's own wording for each rule, and `ValidateAnnotations` takes the section so an operator finds the setting by
  its key.

[ConfigurationBindingTests](../../backend/tests/Reeve.Infrastructure.Tests/Configuration/ConfigurationBindingTests.cs)
binds a value from a JSON section and from an environment variable into each options type through the real
registration. A new options type gets a row there.

## Business events

An event is a record registered under a name; a domain follows it with a handler on the domain's grain
([the rules](../architecture/constraints.md#what-follows-in-another-domain-is-a-business-event)).

```csharp
internal sealed record DeviceRemoved(IReadOnlyList<RemovedDevice> Devices);

services.AddBusinessEvent<DeviceRemoved>("devices.removed");
services.AddFollower<AlertsDomainGrain, DeviceRemoved, RemovedDeviceAlerts>();

events.Raise(db, new DeviceRemoved(removed));
await db.SaveChangesAsync(cancellationToken);

[GrainType("alerts")]
internal sealed class AlertsDomainGrain(BusinessEventInbox inbox) : FollowerGrain(inbox);
```

The handler implements `IFollow<DeviceRemoved>` and writes through `context.Database`. `AddDirectBusinessEvent`
registers an event that is not stored.

## Test projects

| Project | Tier | Needs |
| --- | --- | --- |
| `Reeve.Domain.Tests`, `Reeve.Application.Tests`, `Reeve.Api.Tests`, `Reeve.Api.E2E.Tests`, `Reeve.Infrastructure.Tests`, `ContractsCodegen.Tests`, `Reeve.MatterBridge.Protocol.Tests`, `Reeve.PluginHost.Protocol.Tests`, `Reeve.PluginHost.Tests` | unit | nothing external; parts run on the in-memory persistence provider |
| `Reeve.Api.IntegrationTests` | integration | containerised PostgreSQL/TimescaleDB (Docker). The `ClusterAcceptance` collection runs three replicas against one database to exercise failover, rolling restarts and cross-replica requests |
| `Reeve.Infrastructure.IntegrationTests` | integration | a throwaway database per test with the real migration applied (Docker) |
| `Reeve.Failure.IntegrationTests` | failure | a Compose stack of its own that it starts, breaks and removes (Docker, `oras`), see [the failure suite](e2e-testing.md#failure-suite) |

`backend/tests/Fixtures/` holds small plugin projects that the plugin-host tests load. `Reeve.TestInfrastructure`
is the shared test harness.

A test that installs a plugin or runs a plugin type needs a pool, because an install is refused while no pool exists and a
plugin type that is in no pool does not run. `Reeve.Api.IntegrationTests` seeds the pool `default`, makes it the default
and places the plugin types the factory knows in `Support/PoolSeeding.cs`, which `ReeveApiFactory.ResetDatabaseAsync`
calls after every reset. The unit tests that install into an in-memory database call `TestPoolRows.AddDefault(db)`
and the integration tests of `Reeve.Infrastructure.IntegrationTests` add the pool rows they need. A test of the refusal
without a pool deletes the pool rows first.

Run the cluster acceptance tests alone with `--filter FullyQualifiedName~Reeve.Api.IntegrationTests.ClusterAcceptance.`.
Each acceptance scenario carries a `History` trait, for example `--filter History=Failover`.

A test of a grain or of several replicas uses `BackendTestCluster`
(`backend/tests/Reeve.Infrastructure.IntegrationTests/BackendCluster/`), which starts real silos over a throwaway
database. A test names the number of silos and the services of each replica's main container:

```csharp
await using var cluster = await BackendTestCluster.StartAsync(3, services =>
{
    services.AddSingleton<IDoorbell>(doorbell);
    services.AddBackendSiloService<IDoorbell>();
});
await cluster.Silos[0].Grains.GetGrain<IDoorGrain>("front").Ring();
await cluster.KillAsync(cluster.Silos[2]);
```

The callback runs once per replica, and `AddBackendCluster()` has run before it. The grains of `Reeve.Infrastructure`
and of the test assembly are admitted. Hosted services registered in the callback start once the silo of their replica
is active and stop before it, as in production. `AddSiloAsync` adds a replica, `StopAsync` stops one gracefully and
`KillAsync` ends one without a hand-over; a silo that ended with a fatal error says so in `FatalError`. A start returns
when every replica lists the others as active and grains can be placed on all of them. Orleans chooses the silo of a
grain by load, so a test that needs a grain on a certain silo sets `IPlacementDirector.PlacementHintKey` in the
`RequestContext` of the first call to the address of that silo. A `SiloSetup` in place of the callback takes the rest:
`Silo` for more silo settings, and `Clock`, a `FakeTimeProvider` that drives grain timers, reminders,
`IApplicationClock` and the `TimeProvider` of the main container, while membership, messages and the silo's own
`TimeProvider` stay on real time. Orleans arms a reminder in the background, so a test advances the clock to just before
the reminder and then in small steps until it has fired. Orleans waits for the last part of a millisecond in a loop that
never ends on a clock that stands still, so a test hands a clock to the reminders only through `RemindOn`, whose clock
moves by one tick with every read. A dead silo is noticed after about two seconds and a reminder
may be as short as one second; `ProductionMembership` restores the values of production.

Every host of `ReeveApiFactory` and `TotpReplicaApiFactory` runs its own silo on `127.0.0.1` with a port of its own, so a
second host over the same database joins the cluster of the first. A silo that ends with a fatal error does not end the
test process: the next reset or the disposal of the factory fails and names the error. A reset leaves the schema `cluster`
alone, so grain state and reminders outlive it, and removes every integration setting except the row of the pool
certificate authority: a host holds the authority it read for as long as it runs, and the hosts a test starts later must
trust its silo.

The unit-test job and each integration job pass `--blame-hang-timeout 300s --blame-hang-dump-type none`: a test that
hangs fails the run after five minutes and aborts the rest of its assembly.

The unit-test job builds the unit-test projects once and stops the build servers. It then runs every unit-test project
except `Reeve.Infrastructure.Tests` in one `dotnet test --no-build` step, and runs `Reeve.Infrastructure.Tests` alone in
a step of its own, because its test process grows to several gigabytes with coverage and must not share memory with
another test host. Both steps write TRX results with the prefix `unit`. A failed job uploads them with the blame
`Sequence_*.xml` files as the artifact `unit-test-records-<arch>`, kept for 7 days, and prints the kernel's
out-of-memory records and the memory in use. A test process that was killed from outside shows in the log as
`[FATAL ERROR] Xunit.Sdk.TestPipelineException`; its TRX file carries `Test process crashed with exit code N.`, and
exit code 137 is SIGKILL.

#### Tests of native plugins

`Reeve.PluginHost.Native.Tests` runs the library in a real plugin, a Rust program in
`backend/tests/Fixtures/native-plugin`, started by the launcher, and asks a .NET twin of that plugin the same things, so
both have to behave alike. It runs on Linux and needs the .NET SDK with `clang` and the headers of zlib for NativeAOT,
a C compiler with the static C library, and Rust. A run publishes the library first, which takes minutes; to reuse one,
publish it once and name its directory:

```bash
dotnet publish backend/src/Reeve.PluginHost.Native/Reeve.PluginHost.Native.csproj -c Release --use-current-runtime -o /tmp/libreeve
```

```bash
REEVE_LIBRARY_DIR=/tmp/libreeve dotnet test backend/tests/Reeve.PluginHost.Native.Tests/Reeve.PluginHost.Native.Tests.csproj
```

`PythonPluginInPoolTests` in `Reeve.Api.IntegrationTests` takes a signed Python plugin through the backend and a real pool
process: refused by a pool without Python, installed, started, commanded, held back at an update that needs a newer Python,
and uninstalled. In CI the job `native-plugins` runs it on amd64 with the packages of the SDK version this repository uses.
The test serves the package and the pool's Python itself and downloads nothing. It runs on linux-x64,
needs a C compiler with the static C library, and is skipped unless these variables name its parts:

| Variable | Directory |
|---|---|
| `REEVE_LIBRARY_DIR` | The library published above, from the same sources: a pool refuses the library of another build |
| `REEVE_PYTHON_PACKAGES_DIR` | `reeve-plugin` and `reeve-plugin-dev`, installed with `uv pip install --target <directory> reeve-plugin reeve-plugin-dev` |
| `REEVE_PYTHON_HOME_DIR` | A standalone Python that a pool offers, such as the one `uv python install 3.13` installs |

`Reeve.PluginHost.Tests` holds the tests of the launcher and of the processes in the pool. Its build compiles the
launcher and a test program with `cc`. A test that needs a newer Landlock than the kernel has is skipped.
`backend/native/launch/test-in-pool-image.sh` runs the launcher's tests in the runtime image of the pool. In CI the job
`native-plugins` runs both on each architecture, and the unit-test job leaves `Reeve.PluginHost.Native.Tests` out.

`backend/tests/Reeve.PluginHost.Tests/Python/test-upstream-python.sh` runs plugins in Python with what a pool really
downloads. It builds the image of the pool, and in it the pool's code installs every Python version a pool offers from
python-build-standalone and runs two plugins on each: the example of `reeve-sdk`, and a probe that uses two compiled
packages, `orjson` and `cryptography`, and HTTPS. A server of the test has a certificate the probe is told to trust, and
`github.com` one that only the certificate store of the image can vouch for. When upstream renames its files, the test
fails with the version a pool does not find and the names upstream has. The script needs Docker, the .NET SDK,
[`uv`](https://docs.astral.sh/uv/) 0.14 or newer, a C compiler and the internet, and takes
two options:

| Option | |
| --- | --- |
| `--sdk` | A checkout of `reeve-sdk`, whose last commit is taken, or a branch, tag or commit of it on GitHub. Without the option it is the release this repository uses |
| `--image` | An image of the pool that is there already, built from the same sources. Without the option the script builds one |

`.github/workflows/upstream-python.yml` runs the script every Wednesday on x64 and arm64, and by hand with
`gh workflow run upstream-python.yml --ref <branch> -f sdk=<revision>`. It never runs on a pull request, because it
depends on what others publish. Elsewhere these tests are skipped.

The unit-test job arms the runtime's crash report for every process of its test step, and writes no dump file. When one
of them crashes (a fault in native code, an abort, `Environment.FailFast` or an unhandled managed exception), the failed
job uploads that process's `*.crashreport.json` as the artifact `unit-crash-reports-<arch>`, kept for 7 days. The
process can be the test executable, a pool process or a build node, and the file name carries its pid. A process that is
killed with SIGKILL (the out-of-memory killer, the hang timeout of `--blame-hang-timeout`) or that exits normally leaves
no report, and the artifact is absent when none exists. The report lists every thread's managed and native frames and
marks the crashed thread. The first frames of that thread belong to the runtime's own crash handling; read the frames
below them for the fault site. Native frames carry a module and an offset: resolve those of the runtime's modules against
the runtime build in the report's `configuration.version`, and those of another library against the runner image or package
that library comes from.

CI runs `Reeve.Api.IntegrationTests` as six parallel jobs, each with its own database, split by
`--filter` on the start of the test's full name: three jobs share the `ClusterAcceptance` classes, two take the
other classes whose names after `Reeve.Api.IntegrationTests.` start with A, M or P, and with B, H or W, and the last
runs every test the others do not name. A new class therefore always runs somewhere. No job should run much over 20
minutes; when one does, move a prefix from its filter to another job's and keep the last job's exclusions in step.
The `integration` job in `.github/workflows/ci.yml` holds the filters, and each job uploads its JUnit report as
`test-results-api-<shard>-amd64`.

The egress proxy facts that count pending handshakes per source address connect from `127.0.0.1`, `127.0.0.2` and
`127.0.0.3`, because the limit keys on the source address. Linux routes all of `127.0.0.0/8` to the loopback interface;
on macOS add the aliases first (`sudo ifconfig lo0 alias 127.0.0.2 up` and the same for `127.0.0.3`).

A model-shape change compiles and passes the unit tier while breaking the real database; only the integration
tiers verify it. See the [testing rules](e2e-testing.md#testing-rules).

## Analyzer configuration

Analyzer severities come from the root `.editorconfig`, which does not set `TreatWarningsAsErrors`.
`backend/Directory.Build.props` makes one compiler warning an error: CS4014, a call that nobody awaits.

- Test code: the root `.editorconfig` switches off the rules whose findings are noise in tests (CA1861, CA1859,
  CA2027, CA2012, CA1869, CA2241, CA2219, xUnit1042, xUnit1044 and xUnit1045) for the test projects under
  `backend/tests/`, `backend/contracts-codegen.Tests/`, `backend/src/Reeve.Api.E2E/`, `mobile/`, `services/`
  and `tools/`. Production code keeps every rule. A new test project outside those folders is added
  to the section's glob.

## The Orleans store

`backend/src/Reeve.Infrastructure/OrleansStore/` installs the store of the plugin pools' clusters and of the backend
cluster ([the backend cluster](../architecture/cluster.md#the-backend-cluster)) and has no migration chain. Operators know it as the cluster store: its setting is `ConnectionStrings:ClusterStore`, optional, falling back to
`ConnectionStrings:PrimaryDatabase`. Every object of the store is in the PostgreSQL schema `cluster`.
`OrleansDatabaseOptions.InSchema` sets `Search Path=cluster` on the connection string the store resolves, so the unqualified
names in Orleans' own scripts and statements, the data source `PoolClusterStores` hands to Orleans' ADO.NET providers and
the raw SQL that purges a pool's grain state all land in that schema, and nothing else is on the path. `Scripts/` holds
Orleans' own PostgreSQL scripts (`PostgreSQL-Main.sql`, `PostgreSQL-Clustering.sql`, `PostgreSQL-Persistence.sql` and
`PostgreSQL-Reminders.sql`, the last from `Orleans.Reminders.AdoNet`) as the upstream repository ships them at a tag, in
that order, because the NuGet packages do not carry them; they are embedded in the
assembly and never edited. `OrleansStoreDecision.Decide` turns the version found in the store (the one-row table
`cluster.reeve_cluster_store`), the version this build expects and whether another replica is alive (`LiveBackends`) into `Install`,
`Keep`, `Recreate` or `Refuse`, and `OrleansStoreInstaller` carries it out in one transaction behind an advisory lock of
the database, so concurrent replicas install once. `Install` creates the schema when it is missing; `Recreate` drops the
schema `cluster` with `CASCADE` and installs again, which also drops whatever was made to depend on it. The installer
refuses a connection whose `search_path` does not start with `cluster` (a pooler dropped the startup parameter) and checks
nothing else in the database. The model puts no table in `cluster`, and a test proves that the application's tables survive a reinstall. The expected version is a hash of the scripts plus
`StoreVersion.Revision`, which a change of the installer itself raises: a store at another version is dropped and
installed again at the full stop, and a package bump that leaves the scripts as they are keeps the store. The backend cluster's silo reads and writes the membership and reminder tables under the `ClusterId` and
`ServiceId` `backend`, and the plugin pools' clusters use `pool:{pool id}`. A test fails when the Orleans assembly of the build is not the tag the scripts come from (`OrleansStoreScripts.Tag`), so a package bump stays red
until the scripts are replaced, and Renovate leaves `Microsoft.Orleans.*` to a manual pull request. The installer
recreates only while `LiveBackends` finds no other replica: no other silo of the backend cluster with a heartbeat of the
last 110 seconds, and on a database that a release before 1.6.0 still uses no other unexpired lease in
`reeve_cluster.member`. Changing the scripts or `StoreVersion.Revision` therefore makes the release a full stop. The
test reset of the integration suites leaves the schema `cluster` out of its truncation (`TestResetTablePolicy`).

## Database migrations

EF Core migrations for the host live in `backend/src/Reeve.Infrastructure/Migrations/`, together with the model
snapshot. Scaffold them with the pinned tool (`dotnet tool restore`, then `dotnet ef`), never a global `dotnet-ef`
of another major version. The snapshot names the last migration (`LastMigrationId`), so two branches that each add
one conflict on that line: drop yours and its Designer, take the other branch's snapshot and scaffold yours again.

`dotnet ef` takes `Reeve.Api` as the startup project, so the design-time packages are referenced there and nowhere
else: `Microsoft.EntityFrameworkCore.Design` and `CmdScale.EntityFrameworkCore.TimescaleDB.Design` (which teaches the
tool about hypertables and aggregates). They are marked `PrivateAssets=all` and `Publish=false`, so they
sit in the build output the tool loads and stay out of the published image. A new design-time package follows the same
rule; the published output must not contain `Microsoft.EntityFrameworkCore.Design.dll`, `Mono.TextTemplating.dll`,
`Microsoft.CodeAnalysis.Workspaces*.dll` or the `BuildHost-*` folders.

The workflow, workload and cluster libraries own their own migration histories. The boot order is the cluster
runner, the workflow library's migrator, the host's chain, then workloads.

The directory holds the host's migration chain, applied at boot. A few operations of the first migration,
`InitialSchema`, are written by hand because EF Core cannot express them, and a regeneration must keep them: the unique `lower()` indexes on
`plugin_installations`, `plugin_auto_update_subscriptions` and `rooms`, the retention policy on the
`device_telemetry_hourly` aggregate, the two foreign keys into `automation.workflows`, the two journal indexes on
the workflow library's execution tables, and the `dashboards.view` grant to the Household Member role. Every column
default is declared in the model, so a regeneration keeps them. The third foreign key into `automation.workflows`, the
cascading one of `workflow_enabled_states`, is written by hand in `RemoveWorkflowSwitchWithWorkflow`: the library's table
is not in the host's model.

### Raw SQL in a migration

The idempotent-script generator wraps every `migrationBuilder.Sql()` body in a PL/pgSQL block, where a bare
`SELECT` is illegal. The TimescaleDB provider compensates by rewriting any line whose first token is `SELECT ` to
`PERFORM`, unless the body starts with `CREATE`, `ALTER` or `DROP`. Neither step parses SQL, so:

- a `SELECT` that belongs to a larger statement (an `INSERT ... SELECT`, a CTE, a subquery) must not start its own
  line;
- a standalone `SELECT some_function(...)` must not share a `Sql()` body with leading DDL.

The idempotent-script test checks both.

### Migrations and running replicas

A release with a migration needs every replica stopped, so a migration may drop, rename or tighten what the previous
build reads. A change of a message between replicas stays additive, or its release ships an empty migration, which
keeps builds from running side by side.
