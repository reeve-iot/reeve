# FAQ

Known problems and recurring questions. Problems are listed by the symptom or the exact error, with the cause and
the fix; questions have a short answer. The full symptom tables for a running installation are in
[Troubleshooting](operations/troubleshooting.md); option names and defaults are in
[Configuration](operations/configuration.md).

## Running Reeve

### Does Reeve back itself up?

No. PostgreSQL is the only persistent store and the backup surface; there is no in-app backup button and nothing
warns you that a backup has not happened. Back the database up with your own tooling and test the restore, as in
[Backup and restore](operations/backup-and-restore.md). An installation moves to new hardware the same way: restore
the backup on the new host.

### Does Reeve ship Prometheus, an identity provider or a TLS terminator?

No. It exports metrics, traces and logs and delegates backup, identity and TLS to what you already run. See
[Observability](operations/observability.md) and [Deployment](operations/deployment.md).

### Why does readiness stay green while something is broken?

Readiness covers PostgreSQL, safe mode and the replica's cluster state (a fenced or not yet admitted replica fails it), so most other degradation is deliberately invisible to it. Alert on
`/health/details` instead; it answers in full only to an administrator's session or token. See
[Observability](operations/observability.md).

### Who should hold `workloads.approve`?

Only someone you would trust with root on the nodes. It approves privileged containers, device passthrough and host
paths. In the same way, install a native plugin only from a publisher you would trust to run any program on the
host: nothing sandboxes a native plugin, and network policy and an egress firewall are the only containment.

### The page shows a network error right after a recovery restart

Cause: the restart succeeded. Stopping the host would close the socket that carries the `202` acknowledgement, so
the host acknowledges first and stops a moment later; the page then loses its connection.

Fix: nothing. Wait for the replica to come back and reload.

### Why does a discovery scan report success but miss a device whose plugin runs on another replica?

A scan covers the providers and plugin instances running on the replica that executes it. A plugin loaded only on a
peer contributes nothing to that scan, which still reports success. Results are stored and every replica runs its own
scans, so the inventory converges within one scan interval.

### A request for a just-installed plugin answers 503, or the plugin shows "restart required"

Cause: an install made on one replica reaches the others by broadcast and by catch-up. A replica that has not loaded the
type yet waits up to `Plugins:TypeCatchUpTimeout` (it may have to pull the artifact) and then answers 503. A native
plugin's alert subscribers need a restart only when one could not be built or activated (the badge's reason then ends
with `alert subscribers after restart:` and why). What an install reads and what the badge shows after any other
activation is in [the table of an install's
outcome](architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help);
the replica's log names the failed call and says `blocks not swapped:` and why. A reload or start that fails in the
version's own code leaves no badge when it is the only call that did not succeed and the version was not started under
the compatibility warning, which reads *Backend too old* for every start failure. The blocks then stay at the version
before until an activation succeeds or the backend starts, and the plugin's replica outcomes and the log name the
failure. A plugin without instances has no badge, so its outcome is in the install's response and in each replica's
log.

Fix: retry after the `Retry-After` interval, or restart the replica the badge names. The badge tells a plain
restart-needed apart from a refusal of the artifact (install another version) and from a backend that is too old
(upgrade the host). See [Running several replicas](operations/troubleshooting.md#running-several-replicas).

## Installing and container images

### Plugin install fails with "Access to the path is denied"

The plugins directory must be writable by the application user. The shipped image creates `/var/lib/reeve/plugins`
owned by that user. If you mount a volume of your own there, make it writable by the application user.

### Npgsql fails with "Cannot load library libgssapi_krb5.so.2"

The runtime image needs the `libgssapi-krb5-2` package, which `backend/docker/runtime-deps.sh` installs. When you build
an image on another base, install it as well.

### The PostgreSQL 18 container will not initialise

PostgreSQL 18 refuses a data volume mounted directly at the data root. Mount the volume one level up, as the shipped
Compose files do, and do not override `PGDATA`.

## Networks, proxies and sign-in

### Behind a reverse proxy, OAuth redirects fail or adapter sessions never connect

Cause: an OAuth callback is built from the externally visible URL; if Reeve does not know it, the redirect URI does
not match the one registered with the provider. Adapter sessions are WebSockets, so a proxy that drops the
`Upgrade` request breaks them.

Fix: configure the external URL. Check the proxy with the curl probe the workload diagnostics generate (it carries a
placeholder token and maps `wss` to `https`, since curl cannot dial `wss`). The Manual provider's gateway preflight
dials the base URL without a token: a 401 or 403 means the gateway demands authentication, and any other answer
proves only reachability and leaves the upgrade unknown.

### The workload gateway URL is rejected as loopback, wildcard or cluster-internal

Cause: a Docker sidecar on the shared bridge cannot reach a loopback or wildcard gateway host (a host-network sidecar
can, so that case only gets an informational note), and a sidecar outside the cluster cannot resolve a cluster
Service name (`x.ns.svc` or `x.ns.svc.cluster.local`). The preflight flags these without dialling; a URL it cannot
parse passes.

Fix: give the gateway an address the sidecar's network can route to.

### OIDC sign-in redirects to `localhost`

Cause: the external base URL used to build the redirect and callback URLs is not set, and the built-in default
produces a `localhost` redirect.

Fix: set the OIDC external base URL to the address users reach the application at. It must never be `localhost`.

### Every client appears as one IP address, and rate limits or the sign-in lock hit everyone

Cause: behind an ingress the peer of every request is the ingress controller, and its `X-Forwarded-For` header is not
trusted.

Fix: enable forwarded headers, trust each proxy and count every hop. A TCP proxy without PROXY protocol hides the
client; behind a CDN, let only the CDN's ranges reach the origin, or direct callers can forge the header. The details
and the recovery are in [Signing in, permissions and network access](operations/troubleshooting.md#signing-in-permissions-and-network-access).

### Android passkeys fail their origin check, with nothing logged

Cause: `/.well-known/assetlinks.json` is answered `200` with `content-type: text/html` because the single-page
application's fallback serves the path. That is worse than a 404, because status-only uptime checks pass; Google's
verifier reports `ERROR_CODE_WRONG_CONTENT_TYPE`.

Fix: serve the file as `application/json`, with no redirect. The path is fixed by the Digital Asset Links
specification and has no sub-path form (`https://host/x` never verifies). A one-line check:

```sh
curl -sS -D- -o/dev/null -w '\n--> http_code=%{http_code} content_type=%{content_type}\n' https://reeve.example.com/.well-known/assetlinks.json
```

It passes on `200`, `application/json` and no `Location` header. An ingress `rewrite-target` annotation makes `/api/*`
and the asset-links file answer HTML too, so the chart refuses it at render time. The chart mounts the file with
`subPath`, because a directory mount over `.well-known/` would hide the other files there. See
[Deployment](operations/deployment.md) for `deploy/scripts/verify-assetlinks.sh`.

### Passkey enrolment says the server is not configured, or answers 503

Cause: the enrolment endpoints answer 503 with a specific detail when WebAuthn is not configured on the deployment.
That is a deployment fact, not a fault. An ingress with no healthy backend also answers 503, so the client decides by
the detail and the status together.

Fix: configure WebAuthn (the relying-party identifier and origins) in the deployment. If the 503 carries no such
detail, check the backend and ingress health.

## Plugins and workloads

### A plugin install or update is refused with 403, 422 or 409

- 403: the release declares privileged workloads (host privileges, capabilities, device or host-path access, host
  networking, a network attachment) and the caller lacks `workloads.approve`.
- 422: the caller holds it but did not acknowledge the consent panel, or required new parameters are missing. A
  refusal for a protocol-floor raise means the update cannot keep its session and has to be run another way.
- 409: another replica holds the install lock for that identity, an update with different parameters is already
  running, or the pass was abandoned because the cluster lock was lost. Retry on a serving replica.

An unattended auto-update that escalates privileges is parked for an operator to approve, not failed. A parked
version that needs a newer host is skipped quietly, because approving cannot fix it.

### Uninstall is refused because workload instances did not reach Terminating

Cause: uninstall tears the workloads down and requires every row to reach `Terminating`; a row left in another state
with its instance gone would be reconciled by nobody.

Fix: retry once the workloads can be terminated. When an artifact cannot be removed (a storage fault, or a storage
migration in progress), its digest is written to the audit trail, since it is the only handle on the object once the
record is gone; a storage migration clears by itself.

### A workload stays in PendingConfiguration with a restore-binding reason

Cause: the install chose to restore existing data and the binding could not be applied: persisting it failed, or
several workloads declare the same volume id, which makes `existingClaim` ambiguous so it is dropped. Reeve never
deploys a fresh empty volume in place of a restore.

Fix: a restore binding exists at install time only and cannot be supplied again later; the flag clears only on
uninstall. Uninstall and install again with the binding resolved.

### Sensitive plugin settings show `***`

Sensitive values are returned masked. Submitting the mask back keeps the stored value; with no stored value the key is
dropped. A denied outbound call from a plugin is fixed with a host grant for that plugin, never with an operator
allowlist entry. Operator allowlist entries (the list also covers on-premises hosts that resolve to private ranges)
are read live and need no restart, and an `egress.denied` alert clears itself after the next allowed call to the
same host and port.

### The first install of a first-party plugin warns that it is unsigned

Cause: the official publisher key is not in force. First-party releases are signed with it and the host trusts it by
default, so this means it was revoked on the Trusted keys page, or `Managed:TrustedKeys` is declared and does not list
it. Fix: trust it again, or list it under `Trusted`
([the official publisher key](reference/plugin-distribution.md#the-official-publisher-key-is-built-in)). With
`CompatibilityEnforcement=Warn` a plugin that needs a newer host still installs, and the first-run seed names the
compatibility reason; with `Enforce` the install is refused.

### A plugin auto-update is on hold with "Needs a newer Reeve backend"

Cause: the newest release declares a `minBackendVersion` above this host, or ships builds only for a newer .NET
runtime. Auto-update never installs such a release, under `Enforce` or `Warn`; `Warn` covers an operator's own
install only. A compatible release newer than the installed one is taken instead when there is one.

Fix: upgrade the backend; the next sync releases the hold and installs the release. Reject skips that version.

### A plugin installed under `Warn` is faulted with `incompatible_host_version` after a restart

Cause: the version needs a newer backend and was loaded only because of `CompatibilityEnforcement=Warn`, and its
start failed (typically a missing type or method from a newer plugin API). The host does not fall back to an earlier
version on its own.

Fix: upgrade the backend, or install a release this host supports from the plugin's marketplace page.

### Devices are missing after a plugin version moved

At boot, a plugin type found in a separate install root without an installation record is refused and its version
directories deleted, and an empty per-replica plugin store is re-pulled before the scan. See
[Plugin storage at boot](operations/troubleshooting.md#plugin-storage-at-boot).

### A Manual-provider workload stops connecting after a token rotation

Cause: rotating a token mints a new credential, but the artifact the Manual provider rendered still carries the old
one. The gateway diagnostics show last-known state, not a live count.

Fix: render the artifact again and apply it. Read the live sessions on the gateway panel for the real connection state.

### "Dismiss" on a retained volume removed the Restore option

Cause: dismissing marks the retained-volume row inactive, and the Restore step of a reinstall lists only active rows.
The claim and its data stay on the cluster but cannot be chosen from Reeve.

Fix: reattach a volume whose data may still be wanted; dismiss only a volume that is really abandoned.

### Relocate is missing, or a node selector cannot be edited inline

Relocate exists for Kubernetes only and is hidden when the instance is known to run on another provider (it is shown
while the provider is still unknown). Changing a node selector is a relocation, not an edit, so the edit form offers
no field for it: use Relocate on a Kubernetes instance, plan first, then execute.

### The Orphans card is missing or shows an error

The card renders nothing when no container is stranded. An error means the container runtime cannot be inspected
(the Docker socket is unreachable); that is a state to fix, not a transient failure, and it is not retried
automatically. Restore access to the socket on the host (on Compose, `docker-compose.docker-workloads.yml` and
`DOCKER_GID`) and reload. Leave containers of another installation alone.

### Every workload call fails with 403 on Kubernetes

Cause: workloads are enabled with `serviceAccount.create=false` and no `serviceAccount.name`, so the backend runs
under the namespace's default account with no workload RBAC (the chart refuses to render that combination), or a
hand-edited Role lacks `patch` (every scan Job create then answers 403) or `get` on a resource the provider reads.

Fix: let the chart create the service account and its Role, or give your own the full rule set the chart renders.

## Devices, meters and maps

### Why does a device not appear on the Basic Start screen?

Start lists devices by category. Infrastructure (coordinators, hubs, routers), presence devices and unrecognised
device types are hidden; unavailable devices stay visible. The household's per-device shown or hidden choice beats the
category rule (hidden applies in Basic only). A new integration's devices are found in the Advanced device lists.

### Why do camera tiles show no picture?

A snapshot dials the camera and wakes battery or cloud cameras, so tiles ask for nothing. The picture starts from the
device drawer, or from a tap on the phone unless automatic previews are on. A camera with privacy on is never fetched.

### A meter shows a unit warning

Cause: the meter's unit is checked against the source property's unit and the utility type. `kWh` and `watt_hour`
differ by a factor of 1000, and a convertible unit of the wrong quantity (such as `watt_hour` on water) would be summed
into a meaningless total. `m³` is the spelling vendors print.

Fix: pick the unit the list offers for the utility type and kind, matching what the source property reports. A saved
meter keeps its old kind and unit listed, so editing never drops them silently.

### Which device properties does a utility meter offer as sources?

The classifier looks at the unit first and falls back to fragments of the property key only when the unit says
nothing. Keys containing "heater" are excluded (a water heater's on/off toggle is not a water source), "wastewater" is
classified before "water", and the spellings of `m³` are folded together. A counter reset is a fall to under half the
previous reading; a smaller fall counts no use and becomes the new baseline.

### The map shows grey sheets or blank tiles

Cause: the map measures its container once, when it mounts. A map inside a drawer that is still animating, a hidden
tab, a collapsed section or a container that changes size later keeps its first size and shows grey bands or nothing.
Tiles come from OpenStreetMap, so an installation without internet access shows blank tiles.

Fix: the shared map component re-measures on container resize; use it for any new map. On an installation without
internet access, accept blank tiles or provide a tile source.

## Cameras and media

### A camera tile stays dark with NetworkPolicy enabled

Cause: a hop the camera path needs is not allowed. A denied hop reports no error anywhere: the camera registers and the
pull never connects.

Fix: allow the missing hop (the media plane to the backend for a camera the plane cannot dial, egress for STUN), and
check that the camera's Service exists: a Service that is not rendered does not resolve, and the client logs a single
warning. See [Deployment](operations/deployment.md).

### go2rtc fails with `yaml: line N: did not find expected key` or `exec: rtsp module disabled`

Cause: the remux configuration seeds `streams` as an empty flow mapping, which breaks go2rtc's YAML writer so every
stream registration fails; or it is mounted read-only, and go2rtc rewrites the file it loaded, so its API answers 400;
or `rtsp.listen` is empty, so every transcoding source is refused.

Fix: use the seed the chart ships (no `streams` key), copied into a writable tmpfs owned by the container's user, and
keep a loopback RTSP port different from the plane's.

### MediaMTX refuses every backend request after it starts

Cause: a credential holds a character MediaMTX does not accept. A backslash that forms a valid JSON escape decodes to a
different password, so the plane starts and refuses the backend; any other disallowed character makes it exit.

Fix: use only the characters listed in [Cameras](operations/troubleshooting.md#cameras) for the plane's user and its
environment variable. Compose has no render-time guard for this.

## Matter bridge

### The bridge pod exits with code 78, or stays NotReady

Cause: exit 78 (`EX_CONFIG`) means the LAN interface to advertise on matches no host interface. NotReady means the LAN
interface has no usable IPv6, and the bridge can never be paired.

Fix: name the real interface or an address the host holds, and enable IPv6 on the LAN interface. On Compose, enable
IPv6 on the host itself: a `sysctls:` entry under host networking makes runc refuse to create the container with
exit 125. See [Matter bridge](operations/matter-bridge.md).

### The bridge pod crash-loops or never becomes ready

- A failing liveness probe means the health server did not start; it starts before the gateway session.
- A readiness 503 means the gateway session is not connected or the Matter node has not started.
- An `EX_CONFIG` exit means the pinned interface does not exist or the IPv6 check failed.
- A corrupt exposure document is read as empty and stale controller entries are pruned at start, so neither stops the
  boot. Mapping gaps are reported, never fatal.
- On Docker, a fresh volume at the credential path is root-owned unless the image creates the directory owned by the
  `node` user, as the shipped image does.

### A device exposed in Reeve is missing in Google Home, Apple Home or Alexa

Cause: the device produced no Matter endpoint: its type is not mapped, its plan is empty, or the mapper produced an
endpoint that matter.js rejects. The bridge logs it at warn and counts it in a gauge of exposed devices without an
endpoint; a non-zero value is always a defect worth reporting. Health, the endpoint gauge and the UI look healthy
otherwise.

Also check: a camera with no media plane is exposed as a snapshot camera; coordinators are exposed only when opted in;
Google Home ignores room hints and asks you to place each device.

## Android app

### After sign-out, old names or a stale label remain on a tile, widget or Device Controls

Cause: the system caches Device Controls titles indefinitely and the app can overwrite them only through a live
subscription; Quick Settings tiles repaint only while active; launchers keep a widget's signed-out plate until
something repaints it.

Fix: it clears at the next listening window or sign-in. Taps and commands always re-check the signed-in user.

### The camera view says unavailable on a plain-HTTP server, or sign-in through the browser hangs

Cause: the WebView drops a `Secure` cookie on HTTP, so the embedded preview is anonymous; the app sends `Secure` only
for HTTPS. The system browser runs in its own task, so backing out of it may never deliver a callback.

Fix: use an HTTPS server address. For browser sign-in, the sign-in screen abandons the attempt shortly after the app
resumes and re-enables its controls.

### "Allow all the time" location cannot be granted in one step

Android 11 and later never grant background location together with foreground location. The app asks for precise
location first, then sends you to the system settings for the background grant. A Bluetooth scan also needs location,
so onboarding asks for precise location either way.

### Notifications never appear

Cause: without the `POST_NOTIFICATIONS` grant the system accepts every notification and silently drops it, including
the location service's mandatory ongoing one.

Fix: grant the permission when the app asks; Android drops a request made while another is in flight, so the app asks
again. Channel importance is fixed when a channel is created. The baby monitor's do-not-disturb bypass needs its alert
channel created after policy access is granted, which the app does when it checks readiness and never while an alarm
is showing.

### Passkey creation is refused, or the add-passkey row disappears

The platform refuses to register the same phone twice on one account; the app says so before the tap and demotes the
row. The row is withdrawn only on the two permanent answers no retry changes: no credential provider on this phone,
or a server not configured for WebAuthn. Rate limits, an unreachable backend and a wrong origin come back as refusals
and keep the row.

### Every passkey action reports that passkeys are unavailable

Cause: no credential provider resolves on the phone. The app relies on the Google Play services credential provider;
without it every Credential Manager call answers unavailable. A device too old to serve passkeys reports the same.

Fix: use a phone with Google Play services, or sign in with a password and second factor.

### Why does pairing show a count-up clock and four steps instead of a percentage?

The app makes no progress claim it cannot back: nothing reports a count of devices heard, and commissioning has no
honest percentage. The spine shows the four steps, highlighting only the current one. The clock counts elapsed time
against a "usually 0:30" mark and explains the delay after it. Digits sit in fixed-width cells so they do not jitter
every second.

## Plugin development

### Plugin restore fails with NU1101 for a `Reeve.*` package

Cause: the plugin repository carries a `nuget.config` whose package-source mapping does not route the package to
nuget.org. All Reeve packages are on nuget.org, and the template's `nuget.config` points restore there. A mapping that
lists `Reeve.*` does not match `ReeveWorkflow.*`, because the pattern needs the dot, so that namespace needs its own
entry or restore finds no source for it.

Fix: map every `Reeve.*` and `ReeveWorkflow.*` package to nuget.org, or remove the source mapping.

### Why does `templates/` have its own `Directory.Packages.props`?

Template content is instantiated on its own with `dotnet new`, outside this repository, and the generated projects
carry explicit `PackageReference` versions with no central package file. The nearest props file shadows the
repository root's and turns central package management off for the template tree, so the versions survive extraction.

### Build warning MSB3277 (two EF Core versions) in the plugin development CLI or the bench

The infrastructure project brings one EF Core version and a transitive package another into the tool's output
folder. It has no effect: the tools use only validator helpers built on `MetadataLoadContext` and no EF runtime path.

### Python plugin toolchain fails with `GLIBC_2.39 not found`

The prebuilt `extism-py` linux-x64 binary links glibc 2.38 and 2.39. Use a base image with glibc 2.39 or later:
Debian 13 (glibc 2.41) works, Debian 12 (glibc 2.36) aborts with that error.

### A Go plugin build reports every host import as undefined

Cause: the host-import file has a `_wasm` suffix, which adds an implicit `GOARCH=wasm` constraint. TinyGo's
`-target=wasip1` sets the `tinygo.wasm` tag without that `GOARCH`, so the file is silently excluded and `hostLog` and
`callHost` are undefined.

Fix: give that file no `GOOS` or `GOARCH` suffix. Functions declared with `//go:wasmimport` cannot be used as values
("cannot use ... as value"): wrap them in ordinary forwarders. A Go workflow-block plugin that is declined at load
usually has an empty or unsupported `ValueType`.

## Building Reeve images

### The Matter bridge image build fails while cloning libdatachannel

Cause: the build compiles `node-datachannel` from source, which clones libdatachannel from GitHub. GitHub throttles
anonymous git per source IP, which git reports as `could not read Username for 'https://github.com'`. The condition
is intermittent and can last tens of minutes.

Fix: the build retries the clone, backing off 30 s longer each time (`REEVE_CLONE_ATTEMPTS`, default 8). Passing a
`GITHUB_TOKEN` build secret lifts the anonymous limit, as [image builds](development/image-builds.md#matter-bridge-image)
shows. Secrets are mounted by the `RUN` step that needs them, never passed as build arguments.

### The Matter bridge image build stops at a missing `napi.h`

Cause: CMake's include path is unset. The headers come from `node-addon-api`, not from the published `node-datachannel`
tarball. `node-addon-api` and `cmake-js` are exact `devDependencies` of the bridge, installed by `npm ci` from
`package-lock.json`, and `scripts/build-native.sh` refuses to start when either is missing.

Fix: run `npm ci` before the native build, and update both packages in `package.json` and `package-lock.json`
together (`npm install --save-dev --save-exact cmake-js@<version> node-addon-api@<version>`).
