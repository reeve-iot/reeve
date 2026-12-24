# Image builds

Reeve ships five container images: the backend, the plugin pool, the frontend, the Matter bridge sidecar and the media
plane. The backend and the plugin pool are two targets of one Dockerfile, and each other image has its own. They build everything from source in stages, so a checkout and Docker are all a build needs.

| Image | Dockerfile | Build context |
| --- | --- | --- |
| `ghcr.io/reeve-iot/reeve-backend` | `backend/Dockerfile` | the repository root |
| `ghcr.io/reeve-iot/reeve-plugin-pool` | `backend/Dockerfile`, target `plugin-pool` | the repository root |
| `ghcr.io/reeve-iot/reeve-frontend` | `frontend/Dockerfile` | `frontend/`, plus the repository root as the named context `repo` |
| `ghcr.io/reeve-iot/reeve-matter-bridge` | `services/matter-bridge/Dockerfile` | the repository root |
| `ghcr.io/reeve-iot/reeve-media-plane` | `services/media-plane/Dockerfile` | the repository root |

All builds need BuildKit, which every current Docker with the buildx plugin has.

## Building locally

From the repository root:

```bash
docker build -f backend/Dockerfile -t reeve-backend:local .
docker build -f backend/Dockerfile --target plugin-pool -t reeve-plugin-pool:local .
docker build -f frontend/Dockerfile --build-context repo=. -t reeve-frontend:local frontend
docker build -f services/matter-bridge/Dockerfile -t reeve-matter-bridge:local .
docker build -f services/media-plane/Dockerfile -t reeve-media-plane:local .
```

The frontend image takes the licence file and the operating-system package notices from the repository root, which
is why it needs the `repo` named context. `deploy/docker-compose.build.yml` builds the backend and the frontend
image for [the stack](getting-started.md#running-the-stack).

## Releases

A version tag (`vX.Y.Z` or `vX.Y.Z-rc.N`) starts the release workflow (`.github/workflows/release.yml`). It builds the images and pushes them
to `ghcr.io/reeve-iot/` with the tags `1.0.0`, `1.0`, `1` and `latest` (a prerelease image gets only its own tag),
packages the Helm chart and pushes it to `oci://ghcr.io/reeve-iot/charts/reeve`, and attaches the Android APK
to the GitHub Release. The tag sets the version of the images, chart and APK. The chart's `version` and `appVersion` are set to
the tag, and the chart's default image tags follow it.

A release is built from the tagged commit, not promoted from an earlier build, because the version is compiled into
the binary.

Each image is built natively for linux/amd64 and linux/arm64, on `ubuntu-latest` and `ubuntu-24.04-arm`. Nothing is
pushed until every build job of the release has succeeded. Then each architecture's image is pushed by digest and a
multi-architecture manifest list carries the tags, so the registry holds no per-architecture tags.

## Backend image

`backend/Dockerfile` has these stages:

| Stage | Contains |
| --- | --- |
| `sources` | The .NET SDK image with the NativeAOT toolchain. Restores and holds the sources of both builds |
| `build` | `sources`, with `Reeve.Api` published |
| `native-build` | `sources`, with the library of native plugins (`libreeve.so.1`) and their launcher (`reeve-launch`) built |
| `native-symbols` | The debug symbols of the library only. A release uploads them as the artifact `libreeve-symbols-<arch>`, kept for 90 days |
| `final` | The `aspnet` runtime image, `libgssapi-krb5-2`, the published output and the empty plugin directory |
| `plugin-pool` | `final` plus the library and the launcher in `/app/native`, with the pool process as entry point. The build starts a program through the launcher with the library loaded and fails when that prints an error |
| `production` | `final` as it is. This is the default target |
| `e2e` | `final` plus `Reeve.Api.E2E.dll`. Only the end-to-end suite builds it, see [end-to-end testing](e2e-testing.md#running-the-end-to-end-suite) |

Build arguments:

| Argument | Default | Effect |
| --- | --- | --- |
| `VERSION` | the version in `backend/Directory.Build.props` | Stamped into every assembly, the adapter protocol libraries included, which import that file. A `+` suffix becomes the informational version only |
| `FILE_VERSION` | derived from the version | The assembly file version |
| `DOTNET_ASPNET_IMAGE`, `DOTNET_SDK_IMAGE` | pinned in the Dockerfile | The runtime and SDK base images. Both are Ubuntu 26.04, because the library runs with the glibc it was built with or a newer one |

### The runtime image

Npgsql loads `libgssapi_krb5.so.2` by name, and the `aspnet` image does not ship it. Without it the process logs
`Cannot load library libgssapi_krb5.so.2` and fails to connect when the first connection opens, not at build time.
`backend/docker/runtime-deps.sh` installs the library and creates `/var/lib/reeve`, owned by the application
user, and the build fails if the library is missing from the finished image.

### One .NET release per image

`DOTNET_ASPNET_IMAGE` and `DOTNET_SDK_IMAGE` pin one .NET release each, as an exact version and a multi-architecture
digest, for example `aspnet:11.0.0@sha256:…` beside `sdk:11.0.100-resolute-aot@sha256:…`. Renovate moves the two in one pull
request. A floating tag such as `aspnet:11.0` is not used, because it resolves to whatever the registry holds when
the build runs, so the runtime and the compiler could come from different releases.

The app's `runtimeconfig.json` asks for `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` at the SDK's `X.Y.0`.
A runtime image of another release fails at start with `Framework 'Microsoft.NETCore.App', version 'X.Y.0' not
found`, so the build refuses to finish unless the runtime image carries every runtime the SDK image ships.

### ReadyToRun

`dotnet publish` runs framework-dependent and ReadyToRun (`-r <rid> --no-self-contained
-p:PublishReadyToRun=true`). That trades a larger image layer for less JIT work and less native runtime memory at
start. The runtime identifier comes from `TARGETARCH` (or `uname -m`), so `docker buildx build --platform
linux/arm64` produces arm64 code.

## Frontend image

`frontend/Dockerfile` builds the single-page app with Node and serves the result with nginx. `VITE_API_BASE_URL`
(build argument, empty by default) sets the API base the app is built against; the default calls the same origin.
At start, nginx proxies `/api` and `/hubs` to `REEVE_BACKEND_UPSTREAM` (default `backend:8080`) and answers
`/healthz` for the container health check.

## Matter bridge image

The Matter bridge (`services/matter-bridge/`) compiles `node-datachannel` from source. The published prebuilt
binaries statically link an end-of-life OpenSSL 1.1.1w in the DTLS and SRTP path, so building from source against
OpenSSL 3 is required. The compile pulls libdatachannel from GitHub, and GitHub throttles anonymous git per source
IP, which git reports as `could not read Username for 'https://github.com'`. The condition is intermittent and can
last tens of minutes.

Every input of the native build is pinned. `cmake-js` and `node-addon-api` are exact `devDependencies` installed by
`npm ci` with their lockfile integrity. The libdatachannel tag that `node-datachannel` names is cloned, and the build
then refuses unless the tag resolved to the commit `scripts/build-native.sh` pins for it (its submodules are pinned
by that commit), so a tag moved upstream fails the build instead of shipping. A `node-datachannel` update that names
a new libdatachannel tag needs its commit added to the script:
`git ls-remote https://github.com/paullouisageneau/libdatachannel.git 'refs/tags/<tag>^{}'`.

`scripts/build-native.sh` retries the clone, backing off 30 s longer each time. `REEVE_CLONE_ATTEMPTS`
sets the number of attempts (default 8). A `GITHUB_TOKEN` build secret authenticates the clone and lifts the
anonymous limit; any token with read access to public repositories will do. The token is mounted only by the `RUN`
step that clones, passes through a git configuration file deleted in the same step, and the cloned tree's `.git`
directories are removed, so no layer carries it. Pass it with:

```bash
docker build -f services/matter-bridge/Dockerfile --secret id=github_token,env=GITHUB_TOKEN -t reeve-matter-bridge:local .
```

The runtime stage starts from `node:26-bookworm-slim` and takes only `node_modules` and the compiled TypeScript. It
refuses to build when `node_datachannel.node` is missing, when a prebuilt platform package is present, when any
OpenSSL 1.x string is in the shipped modules, or when the binary does not declare OpenSSL 3.

## Dependency installs

CI jobs and the released images install npm packages with `npm ci --ignore-scripts`, so no dependency's lifecycle
script runs. No locked package needs one. A dependency that does gets its own step after the install (`npm rebuild
<package>`), and a tool that fetches its own payload runs it by name, as the e2e job runs `playwright install`.

## Other images

`deploy/test-broker/Dockerfile` is the MQTT broker fixture the test stacks use. It copies files over a published base,
installs nothing and runs as the `mosquitto` user.
`tools/visual.Dockerfile` is the visual harness's browser image; `tools/visual.sh` runs it as the calling user.
