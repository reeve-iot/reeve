# Contributing to Reeve

Thank you for wanting to make Reeve better. Bug reports with clear steps, corrections to the docs and changes to the core
are all welcome, and this page tells you how to get a change merged. If what you have in mind is support for another
device or service, that is a plugin: it lives in your own repository, and
[your first plugin](docs/development/plugin-contribution-kit.md) shows how to write one.

## Setting up

Install the .NET 11 SDK, Node.js 26, Docker with Compose, and `openssl`. A dev container is included. From the
repository root:

```bash
cd deploy && cp .env.example .env
echo "REEVE_VERSION=local" >> .env
echo "COMPOSE_FILE=docker-compose.yml:docker-compose.build.yml:docker-compose.docker-workloads.yml" >> .env
./scripts/setup.sh                   # the secret files under deploy/secrets/ and the Docker socket's group
docker compose up -d --build         # TimescaleDB, backend and frontend, built from the checkout
```

To run plugins, add a plugin pool, which Reeve deploys through a workload provider
([getting started](docs/development/getting-started.md)). An MQTT plugin connects to the broker you run.

Build the code:

```bash
dotnet build Reeve.slnx                                                  # backend, services and mobile core
cd frontend && npm ci && npm run build                                   # web application
dotnet build mobile/Reeve.Mobile/Reeve.Mobile.csproj -f net11.0-android  # Android app, optional, needs JDK 21
```

[README.md](README.md) has the fuller setup path and [docs/development/](docs/development/README.md) the
contributor guides.

## Architecture rules

Dependencies flow `Api` to `Infrastructure` to `Application` to `Domain`. `Application` declares interfaces and
`Infrastructure` implements them, so `Application` never references `Infrastructure`.

A plugin may reference `Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`, `Reeve.Contracts` and NuGet packages, never
`Reeve.Application`, `Reeve.Infrastructure`, `Reeve.Domain` or `Reeve.Api.Contracts`. Plugins live in their own
repositories and compile against the published SDK packages. Nothing in this tree references one, and they load through
the plugin host at runtime.

Plugins own vendor translation. Core code dispatches on capability and kind, never on a plugin's identity or a
vendor's field names. Adding a device type, a capability or a canonical value is a change to the canonical model, not
a special case in a feature.

Build-time tests check both reference rules. Details are in
[docs/architecture/constraints.md](docs/architecture/constraints.md).

A release with a migration needs every replica stopped. A release without one may roll, so replicas of two builds then
run side by side over one database, and a change of a message between replicas stays additive or ships with an empty
migration.

## Coding conventions

Backend: `Nullable` and `ImplicitUsings` are on, configuration uses the options pattern, and custom exceptions are
grouped per feature in `*Exceptions.cs`. The database schema is one EF Core migration in
`backend/src/Reeve.Infrastructure/Migrations/`, applied at boot.

Frontend: strict TypeScript with no unused locals or parameters, and ESLint with no warnings. Feature code lives in
`src/features/`, shared code in `src/lib/` and DTO mirrors in `src/contracts/`. There is no `.js` under `src/`.

No method may exceed a cognitive complexity of 15 (S3776). The rule is on in SonarQube Cloud and reports on the pull
request; split the method rather than raising the limit. `backend/src/Reeve.Api/Program.cs`, the composition root, is
wiring and is exempt from the rule.

Mobile: `Reeve.Mobile.Core` stays free of MAUI types. The companion app is read-oriented, and complex editing belongs
in the web application.

Fixtures that only need a name use `registry.example`, `example.com` or `octocat/...`. Example IP addresses come from
the documentation ranges (192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24).

## Comments

Source code carries no comments. Say it with names, types and tests. A reason, an invariant or a consequence that the
code cannot show goes into the documentation: a rule of the system into
[docs/architecture/](docs/architecture/README.md), anything an operator needs into
[docs/operations/](docs/operations/README.md) or [docs/faq.md](docs/faq.md).

The exceptions are tool and compiler directives, doc comments on the public API of the published packages and on the
API controllers, doc comments in `Reeve.Api.Contracts` that feed the generated OpenAPI document, the comments in the
Helm values and templates, and licence headers of vendored files.

## Testing

Run what your change touches, and open the pull request once all of it is green.

Backend, from the repository root:

```bash
dotnet test Reeve.slnx --filter "FullyQualifiedName!~IntegrationTests"
dotnet test Reeve.slnx --filter "FullyQualifiedName~YourTestName"
```

An unfiltered `dotnet test Reeve.slnx` also runs the integration projects. They run against real containerised
TimescaleDB through `WebApplicationFactory`, so Docker must be running. Never use an
in-memory or SQLite substitute, because the schema, the time-series behaviour and the concurrency semantics are what
is under test.

A test that asserts a path allocates nothing measures it with `backend/tests/Shared/ThreadAllocations.cs`. The helper
runs one unmeasured pass of the delegate, then three measurement windows, and returns the smallest, so one-time runtime
work on the thread does not count while an allocation on every call still does. The assertion stays `Be(0)`: no
threshold above zero, and no hand-written `GC.GetAllocatedBytesForCurrentThread` window in a test.

A test whose result depends on how fast the machine is, such as a latency, percentile or throughput bound measured
with a real clock, carries `[PerformanceFact]`. These are skipped unless
`REEVE_RUN_PERFORMANCE_TESTS=1` is set, and CI does not run them.

Frontend, from `frontend/`:

```bash
npm test             # vitest, single pass
npm run test:watch
npm run lint
npm run typecheck
```

Mobile:

```bash
dotnet test mobile/Reeve.Mobile.Tests
```

End-to-end tests run Playwright against a real containerised stack. See
[docs/development/e2e-testing.md](docs/development/e2e-testing.md). CI runs them every night, and on a pull request or
a push to `main` or a `release/` branch that changes the backend, the frontend, `services/adapter-protocol/` or the
E2E stack; they can also be started by hand from the Actions tab (E2E workflow).

Tests use no fixed sleeps to wait for a result, and a test never hard-codes `/tmp`. A test that asserts a refusal pins
the specific failure, because a test that accepts any error also passes when the code breaks in an unrelated way.

When you change a database statement, a comparison of the old and new query plans helps the review. If you can, run
[tools/sql-plan-compare](tools/sql-plan-compare/README.md) and include the result in the pull request. It needs a
dump of a Reeve database that you supply.

## Commits

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/): `type(scope): description`.

Types are `feat`, `fix`, `refactor`, `test`, `docs`, `chore`, `style` and `perf`. Scopes are `backend`, `frontend`,
`mobile`, `plugin`, `docs` and `ci`. The first line is under 72 characters and in the imperative mood. A breaking
change carries `BREAKING CHANGE:` in the footer.

## Submitting a change

1. For a significant change, open an issue first so the approach is agreed before you write it.
2. Branch from `main`, then write the code and its tests.
3. Run the build, lint, typecheck and the test suites your change touches.
4. Update the documentation. New behaviour goes into [docs/reference/](docs/reference/README.md), a new term into
   the [glossary](docs/architecture/glossary.md), a hard rule into
   [docs/architecture/constraints.md](docs/architecture/constraints.md), and anything an operator sees into
   [docs/operations/](docs/operations/README.md).
5. Open a pull request against `main`. Say what changed, why, and how you verified it. If you could not run
   something, say so.
6. Address review by pushing follow-up commits rather than force-pushing over a live discussion.

CodeRabbit reviews a pull request once, when it is opened against `main` or a `release/` branch. Later pushes are
not reviewed automatically: comment `@coderabbitai review` to review the commits since the last review, or
`@coderabbitai full review` to review the whole change again. Renovate's pull requests are skipped. Its settings live
in `.coderabbit.yaml`.

CI runs on every pull request against and every push to `main` or a `release/` branch, and every night on the newest
`main` through GitHub Actions (`ci.yml`): the backend build, unit and integration tests, the end-to-end suite, the
mobile unit tests, the protocol package tests, the frontend tests and lint, the Matter bridge typecheck and tests, the
contracts code-generation check, the Helm checks and the Compose configurations. On a pull request and a push each job
runs only when a path it depends on changed: a change to the docs alone runs none of them, and a change to the
frontend alone skips the backend build and the integration tests. The `changes` job in `ci.yml` lists the paths behind
each job; when a job starts reading files from a new place, add that place to its list; the `sonar` list names every
path the SonarQube Cloud analysis reads. A change to `ci.yml` or `e2e.yml` runs every job, and so do the nightly run
and a run started by hand. A pull request needs a green pipeline to merge.
CodeQL runs from its own workflow, `.github/workflows/codeql.yml`, and skips `backend/tests`, because that tree holds test doubles such as a mock OAuth provider.
`.github/workflows/upstream-python.yml` runs Python plugins on the Python releases a pool downloads, every week and by
hand, never on a pull request
([tests of native plugins](docs/development/backend-projects.md#tests-of-native-plugins)).
The SonarQube Cloud analysis runs on a pull request and a push that change a path it reads (every folder it
analyses, the .NET build files, `.github/` and the root configuration files), and on a run started by hand; a change
to the docs alone skips it, and so does the nightly run. It reuses the work the pipeline already does: the build job
starts the analysis before it builds the solution and the contracts code generator, then uploads the `.sonarqube`
folder, which also holds the scanner's home; the .NET unit test jobs (amd64), the frontend job and the matter-bridge job (amd64) collect coverage and upload
their OpenCover and LCOV reports; the `sonar` job downloads all of them into the same workspace paths and runs the
scanner's `end` step. A run that analyses forces the build job, and on a push also every job that reports
coverage, so the analysis of `main` or a release branch always carries the coverage of every language. The `sonar`
job runs only when every job it waits for passed or was skipped, so a failed test never uploads partial coverage. Without the
`SONAR_TOKEN` secret, as on a fork's pull request, nothing begins, no coverage is collected and the job is skipped. It
never waits for the quality gate. The scanner turns warnings-as-errors off for the build it wraps; the libraries that
make analyzer warnings errors are built again, with them on, by the unit test jobs. A .NET test project reports coverage only when it references `coverlet.collector`.
The Vitest LCOV reports write their paths relative to the repository root, which is where SonarQube Cloud resolves
them.

Every language uses the built-in **Sonar way comprehensive** quality profile. Everything else about the analysis lives
in `.github/sonarqube/SonarQube.Analysis.xml`, which the scanner reads through `/s:`: the exclusions, coverage settings
and the rules the repository turns off. SonarQube Cloud raises only rules scoped to test code in the test projects.

The C# rules turned off:

| Rule | Why it is off |
|---|---|
| S108 empty block | An empty `catch` of a named exception is the deliberate form here, and the rule asks for a comment, which the code does not carry. Swallowing a generic exception is still caught by S2486. |
| S3267 loop to LINQ | A plain loop is kept where it allocates less; the choice is not a defect. |
| S3358 nested ternary | Style only. |
| S2325 could be static | Duplicates CA1822, which the build already reports. |
| S3265 bitwise on a non-flags enum | Npgsql composes `NpgsqlDbType.Array` with an element type by bitwise or; that is its API. |
| S1994 loop counter not in the condition | Flags the `for (var attempt = 1; ; attempt++)` retry form. |
| S3871 exception type not public | Internal exceptions that never leave the assembly are deliberate. |
| S1075 hard-coded path | Flags documented default paths and URIs. |
| S2094 empty class | Flags marker types. |
| S2699 test without an assertion | Tests prove behaviour through awaited signals and shared helpers that the rule does not recognise. |
| S3236 caller information passed explicitly | A guard on a member of an argument passes the argument's name, so `ParamName` names a parameter, as S3928 asks. |
| S6667 exception not passed to the log call | An expected condition, such as a timeout the code waits for or a lost race, is logged as a sentence; its stack trace says nothing. |
| S107 too many parameters | Constructors take their injected dependencies, and internal helpers take the state they work on explicitly. A parameter object made only to lower the count adds a type without making the code clearer. |

The rules turned off in the other languages:

| Rule | Where | Why it is off |
|---|---|---|
| S3358 nested conditional | TypeScript, JavaScript, Python | Style only, as in C#. |
| S107 too many parameters | Python | As in C#. |
| S6759 React props read-only | TypeScript | Props are never assigned in this code base, and React does not mutate them; wrapping every props type in `Readonly<>` changes nothing at run time. |
| S7679 shell function parameters assigned to locals | shell | Style only; short functions read `$1` directly. |
| S8707 / S8705 path and argument injection | `tools/**` (Python), `frontend/e2e/**` (TypeScript) | Developer scripts take paths and arguments from the person who runs them on their own machine; there is no untrusted caller. |

A rule is turned off here, with its reason in a table, never in the SonarQube Cloud quality profile. A single
finding that is wrong, or one the code keeps on purpose, is marked as a false positive or won't fix in SonarQube Cloud.

No credential, token or private address may appear in the diff.

## Writing a plugin

Plugins live in their own repositories and compile against the released SDK packages, not against a
local project reference. [Your first plugin](docs/development/plugin-contribution-kit.md) walks from the template to a
published release, and [docs/development/](docs/development/README.md) lists the other guides. The SDK itself, the
`reeve-plugindev` tool, the template and the test kit are built and released from
[the SDK repository](https://github.com/reeve-iot/reeve-sdk); to change one of them, open a pull request there, following its [CONTRIBUTING.md](https://github.com/reeve-iot/reeve-sdk/blob/main/CONTRIBUTING.md).

Before you publish, read [docs/architecture/security/plugin-trust.md](docs/architecture/security/plugin-trust.md).
Operators decide whether to trust you; make that decision easy by signing releases and requesting the
narrowest permission set your plugin actually needs.

## Releasing

Maintainers cut a release like this. Steps 1 to 3 land on `main` for the first release candidate of a minor release,
and through a pull request against the release branch for every later tag of that line:

1. Set the release in `<Version>` of `backend/Directory.Build.props`, in the default of `REEVE_VERSION` in
   `deploy/docker-compose.yml` and `deploy/docker-compose.multi.yml`, and in the install commands of the documentation.
   A checkout of the tag runs the images its Compose files name; the CI job "Compose configurations" compares them with
   `<Version>`. The images, the chart and the APK take their version from the tag; `version` and `appVersion` in
   `deploy/helm/reeve/Chart.yaml` are optional.
2. Check what changed since the last release. A release with a migration needs every replica stopped. A change of a
   message between replicas stays additive, or ships with an empty migration so that builds do not run side by side.
3. Add a `## [X.Y.Z] - <date>` section to [CHANGELOG.md](CHANGELOG.md). A prerelease tag such as `v1.1.0-rc.1` needs
   its own `## [1.1.0-rc.1]` section, or the release notes build fails and nothing is published.
4. Push the tag `vX.Y.Z` on the release branch of its line (see below).

### Release branches

Every change lands on `main`. When a minor release reaches its first release candidate, a branch `release/X.Y.0` is
cut from `main`, and every tag of that line is pushed on it: the release candidates `vX.Y.0-rc.N`, the release
`vX.Y.0` and its patches `vX.Y.Z`. From then on `main` is the next minor release. A release branch is protected like
`main`: it takes changes only through reviewed pull requests and is never force-pushed or deleted.

Apart from the preparation of its next tag, a change reaches a release branch only as a backport of a change already merged to `main`, and only when it is a
security fix or a fix of a significant defect; features and other fixes wait for the next minor release. A backport is
a pull request against the release branch that cherry-picks the change from `main` and adds its entry to the CHANGELOG
section of the next tag of that line. A fix whose code no longer exists on `main` goes to the release branch directly.

`release.yml` first builds everything: the five images, the Helm chart, the Android APK and the release notes. Only when
every build has passed does it push the images to ghcr.io (tags `X.Y.Z`, `X.Y`, `X` and `latest`; a prerelease image
gets only `X.Y.Z-rc.N`) and the chart to `oci://ghcr.io/reeve-iot/charts/reeve`. The GitHub Release, with the CHANGELOG
section as notes and the APK attached, is created last. A tag with a hyphen (`v1.1.0-rc.1`) makes a prerelease with no
`latest` image. The platform publishes no NuGet or npm package: the plugin SDK, its packages, the template and the
`reeve-plugindev` tool are released from [the SDK repository](https://github.com/reeve-iot/reeve-sdk/blob/main/CONTRIBUTING.md#releasing),
and a platform release that adopts a new SDK raises `ReeveSdkVersion` in `Directory.Packages.props` first.

`latest` moves to the stable tag pushed last. Releasing a patch for an older line moves `latest` to that patch.

The tag sets the version of the images, chart and APK. The Android `versionCode` is the workflow run number,
so renaming `release.yml` restarts it at 1. The app bundle for Google Play is the artifact `android-app-bundle` of the
release run, kept for 30 days. The other build artifacts are kept for 7 days. Within that window, *Re-run failed jobs* repeats
only the jobs that failed. After 7 days the artifacts are gone, so a failed publish job cannot be repeated on its own. *Re-run all jobs* then
rebuilds everything and pushes the image tags again over the published ones, so use it only when nothing was published
yet.

## Licence

Contributions are made under the project's [MIT licence](LICENSE): by submitting a change you agree that it is
distributed under the same terms.

## Reporting a security issue

Do not open a public issue. Report it through GitHub private vulnerability reporting on
[`reeve-iot/reeve`](https://github.com/reeve-iot/reeve/security/advisories/new); [SECURITY.md](SECURITY.md) has
the scope and what happens next.

## Code of conduct

Participation is governed by the [Contributor Covenant](CODE_OF_CONDUCT.md). Conduct reports go through the
same private reporting channel.
