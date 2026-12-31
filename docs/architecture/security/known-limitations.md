# Security boundaries

Reeve signs people in, checks their rights on every request, encrypts the secrets it stores and guards the outbound
requests of its core features. The rest belongs to your network, your platform and the people you give rights to. This
page draws that line entry by entry: what to do or how something works, and what to know before you rely on it. The
models behind the entries are described in [authentication](authentication.md), [authorization](authorization.md),
[network egress](network-egress.md), [plugin trust](plugin-trust.md) and [secrets and audit](secrets-and-audit.md).

## What to set up first

- Put HTTPS in front of Reeve, set the [trusted networks](#set-the-trusted-networks-to-your-proxy) to your proxy, and
  let nothing reach the backend around it.
- Keep the database, the ports of the plugin pools and the [remux API](#keep-the-remux-api-inside-your-network) inside
  your own network. On Kubernetes that takes a [network policy](../../operations/deployment.md#network-policy) of
  yours. On a Docker host, keep containers you do not trust off Reeve's networks and close the ports with a host
  firewall.
- [Install plugins](#a-plugin-is-trusted-code) only from publishers you would let run any program on the server, and
  leave the `workflows.scripting` permission with administrators.
- [Choose strong bootstrap secrets](#choose-strong-bootstrap-secrets) before the first start, [wrap the key
  ring](secrets-and-audit.md#wrapping-the-key-ring-with-an-external-kek) with a key kept outside the database, and
  guard backups like the secrets in them.
- Give every role and every [personal access token](#give-a-personal-access-token-a-narrow-scope) only what it needs.

## Code that runs with full trust

### A plugin is trusted code

Install plugins only from publishers you would let run any program on the server, and pin or trust their signing keys.
A plugin can reach whatever its process can read or connect to, whatever its declared permissions say: the permission
prompt is consent and an audit trail, not containment.

A plugin runs in a [pool](../plugins.md#the-connection-of-a-pool), a container of its own: a .NET plugin in the pool's
process, a native plugin, which is a Linux program, in a process beside it. Reeve deploys the pool as an application
through the workload provider, which runs it as the user and group 1654 with a read-only root file system, a disk
scratch directory for its files and a memory scratch `/tmp`, on the provider's network ([the pool's
settings](../../operations/plugin-pools.md#settings-of-the-pool)). It has the network of its own container or pod and
none of the backend's files, secrets, environment, loopback or ServiceAccount token (what a pool shares is [stated in
plugin trust](plugin-trust.md#what-a-plugin-of-the-default-pool-shares-with-the-backend)). See [how a plugin
runs](plugin-trust.md#how-a-plugin-runs).

A native plugin is separated from the pool and from other plugins by its process and, where the kernel has it, by
Landlock. This limits accidents and is no containment ([what separates a native
plugin](plugin-trust.md#what-separates-a-native-plugin)). Four things to arrange around it:

- **Limit its network from outside.** Put a network policy or an egress firewall around the pool containers. Without
  one, a native plugin opens any port to any address the container reaches, as a .NET plugin does: the kernel's own
  means covers TCP ports only and no addresses.
- **Run the pools on Linux 6.12 or later with Landlock on.** On a kernel without Landlock the plugin can read the
  pool's files, its environment and token, and the files of other plugins. The pool starts it all the same and logs a
  Warning, because the plugin is trusted code either way. Before Linux 6.12 it can also signal the other processes of
  the pool, which the pool logs as well.
- **Give a plugin that needs much memory a pool of its own.** The memory limit of a native plugin counts the data of
  one process. A process it starts has the same limit again, and shared memory and the files in its private directory
  below `/tmp` are not counted. All of it counts toward the pool's container. When that runs out, the kernel may end
  the whole container on Kubernetes, with every plugin of the replica.
- **Keep the backend and the pools on nodes of one architecture.** The backend picks the build of a native plugin for
  the platform it runs on itself and does not ask the pool for its own. In a cluster of mixed nodes a pool on the other
  architecture gets a program it cannot start, and the instances fault with a text that says so.

A pool runs a plugin from its own copy of the build, which it fetches into `reeve-pool-files/{pool id}` in its disk
scratch directory, mounted at `/var/lib/reeve`. Four things follow ([the pool's
directory](../plugins.md#the-pools-directory-for-plugin-files-and-its-fetch)):

- Restart the pool to free the space and to remove the files of a type that must be gone. The pool holds a copy of
  every build it has run until its process starts again, and it empties the directory only then. An uninstall, an
  update and a release leave what was fetched, so the files of an uninstalled type, and of every earlier version, stay
  on the pool's disk until the pool or the backend restarts, and the directory grows by one build per version the pool
  has run.
- One pool process uses one directory, and nothing locks it. A second process started on the same directory empties
  it, and the first refuses its next load with a text that says to restart the pool. Each replica of a pool has a
  directory of its own, so the case is a directory mounted by hand into two containers of one pool.
- The operating system maps a native library as executable, so a library of such a plugin fails to load from a file
  system mounted `noexec`, which a temporary directory often is; the plugin's call that needs it fails. The pool's
  files directory is a disk directory and not a `tmpfs` for that reason.
- A plugin writes nothing in the directory of its build, in any pool. Landlock refuses it to a native plugin. A pool refuses the next
  load of a build whose copy holds a file that is not listed. The check runs when the pool loads the build: a start and
  a scope open that has to load it fail with a text that names the file and says to use a release that does not write
  there. A scope open that finds the build's context already loaded is not checked, and a file that the runtime reads
  after the build was loaded, a dependency or a native library it loads lazily, is not checked again; neither is
  detected, and the rule holds all the same. A restart of the pool does not end it, since the next start fetches a clean
  copy and the plugin writes the file again. The pool neither removes the file nor tolerates it, because an unlisted
  file beside the assembly could be loaded.

A file written in the copy of a pool never reaches the backend's signature check, because the backend does not see the
copy. The backend does not detect the file for a build whose signature it does not verify: a build that is not
signed, a build whose signer no configured key accepts, or any build on a platform that cannot verify signatures; the
rule holds all the same.

### What a signature says about a manifest

Keep the database writable only by the backend. A plugin's `reeve-plugin.json` carries the `declared` section that the
backend builds the plugin's type, its workflow blocks and alert subscribers from. The signature of a signed release
covers the manifest together with the files ([signing](../../reference/plugin-distribution.md#signing)). After the
install the backend reads the section from the installation record, so whoever can write the database can change it.

Verification before the first use limits what such a change buys: the pool describes the plugin at the first use of a
type on each pool process and the backend refuses the type when the description differs from the section, so a section
cannot make an assembly do or declare something it does not contain. A native plugin is described from the declaration
packed into its build, and its program is checked for the operations the declaration needs, not for its texts. The
section grants nothing by itself: every permission, host and device type a plugin holds is an operator's grant, clamped
to what the manifest requests, and consent is recorded per grant, so a changed section can widen only what a plugin
requests and never what it holds.

### The egress guard covers the client Reeve gives a plugin

Requests through the HTTP client the host vends to a plugin pass the guard and reach the granted hosts only. A plugin
that builds its own client reaches any address, and the call appears in neither the block log nor the call log. To limit
those calls too, put a Kubernetes network policy or an egress firewall around the backend and the pools.

### The egress proxy and a plugin's own sockets

A plugin sends its vended HTTP client's requests through the backend's SOCKS5 proxy, where the grant and the address
rule apply: a plugin of a [pool](../plugins.md#the-connection-of-a-pool) goes through the proxy's listener, which
exists when `Plugins:Pools:EgressProxy` is set. Its own sockets do not pass the proxy. A pool has the network its
operator gives its container, so a raw socket or a client the plugin builds itself reaches any address the container
reaches, and the backend sees nothing of it. A network policy or an egress firewall around the backend container and
around the pool containers sets the limit for those.

Give .NET plugins that must be kept apart a pool each. For them the unit of isolation is the pool process, not the
instance or the scope: every .NET plugin type assigned to a pool shares that pool's process, and no configuration
separates two of them from each other. The backend authenticates the pool, not the binding, so their code can name any
instance and any binding of its pool on every `host.*` call. Within the grant of the one it names, that includes
reading its tokens and configuration and using its egress grant; it can also read the proxy credentials of every
binding in the process from memory, so one binding can borrow another's egress and file certificate reports for it. A
native plugin names only the instances and scopes of its own process and holds only their credentials. See [the pool
process is the unit of isolation](../plugins.md#the-pool-process-is-the-unit-of-isolation).

Keep the proxy's port and the pools' network private. The password crosses that network in clear, because SOCKS5
username and password authentication is not encrypted, and it protects one binding and its allowlist, not the backend.
Every destination host name and port and the whole request and answer of a plain-HTTP target cross that hop in clear
too, and TLS on the pool's gateway URL does not cover the proxy's port. When that URL is `http` or `ws`, the session
itself is unencrypted as well ([with the Manual provider](../../operations/plugin-pools.md#with-the-manual-provider)).

The proxy password of an instance is its pool id under ASP.NET data protection, which every replica can check and which
does not change with a restart of the instance. A password that was read off the network therefore stays valid, at every
replica, for as long as the instance is enabled and its type is assigned to that pool. The password of a type scope is
random, held in memory by the replica that opened the scope and valid at that replica only; presented to another one it
is answered as wrong credentials.

What else an operator should know:

- The listener is open to whoever can reach its port. Who can reach the port is the operator's network setting.
- The 128 handshakes that may be pending are one pool for every binding of the listener and are counted before
  authentication. The listener also counts the places per source address, so one address holds at most 64 of them, and
  the refusing Warning is throttled ([the limits](network-egress.md#limits), [the
  log](network-egress.md#what-the-log-holds)). Established relays and dials in progress are unaffected. The listener has
  no limit on authentication attempts, since a password is 32 random bytes.
- Each binding has at most 256 relays, and every relay holds two sockets on the backend. Nothing bounds the total
  number of relays across bindings. An idle relay holds no buffer; a buffer is rented only while a chunk is being
  copied.
- The host in a refused admission is whatever the pool names, checked for syntax only, so a pool process can create
  blocked-egress rows and `egress.denied` alerts for hosts outside its grant. It cannot clear them: an alert is cleared
  only by a connect through the proxy.
- A denied admission and a refused connect are recorded for every attempt, so a plugin that loops on a host outside
  its grant fills the bounded blocked-egress recorder.
- A pool can report certificate rejections only for hosts its binding's grant admits, but under a wildcard grant it
  can raise alerts for any number of distinct hosts; no cap on distinct alerts is applied.
- A pooled binding reports the acceptance of at most 1024 distinct host and port pairs: a certificate alert the pool
  raised for any further pair is not cleared by an acceptance. It also remembers the backend's yes for 1024 pairs, and a
  request to any further pair asks the backend every time.
- A host a pooled plugin uses over TLS on two or more ports produces no certificate reports, so a rejection for
  that host raises no `tls.certificate_rejected` alert. The request is refused.

See [egress of a pooled plugin](network-egress.md#egress-of-a-pooled-plugin).

### Do not pause a pool container

Leave a pool container running, and give it a restart policy. A pool that is frozen, such as a paused container, can
run its old copies of the instances for a moment after the backend has started them again elsewhere.

The backend cannot end a process in another container. When the pool's silo is lost, the backend's clients stop
reaching it and the pool's instances are started again only after the cluster has declared the silo dead, counting on
the pool to have exited by then. A frozen process that thaws after that finds its silo declared dead, stops that silo
with its old copies and starts a new one. Until then the calls of the old copies to the backend fail, because their
silo is gone. Their connection leases are not lost: a pooled lease is kept by the pool process itself, so a frozen copy
still holds the leases it granted itself and the backend cannot take them. What the copies do on their own, over a
device connection of the plugin's own, the backend does not see. A .NET plugin that does not stop within 5 s keeps
running until the process is replaced; a native one is killed.

### Restart a pool whose mirrored metrics grow

The backend mirrors the meters a pool declares and caps them at 256 meters and 1024 instruments, counting an instrument
that the pool completed as gone. A completed instrument keeps its .NET instrument in a meter that holds another one, so
a pool that completes and recreates instruments grows the meters of the backend replica that mirrors them until its
pool process leaves the pool's membership or the pool leaves that replica's roster. A plugin in any pool can cause
this, and the token of a pool admits only a process the operator started from the backend's image. A restart of the
pool clears it: the mirror of a pool process is replaced when it restarts and released when its silo leaves the pool's
membership. See [what the backend takes on trust from a
pool](plugin-trust.md#what-the-backend-takes-on-trust-from-a-pool).

### Mirrored metrics after a replica leaves a pool's registry

The pool sends its plugin metrics to one backend replica and keeps it while that replica stays registered. A backend
replica that drops out of the pool's registry while it keeps running, for instance after a long stall, is replaced by
another replica, and the mirror it holds is not told. It keeps exporting its last mirrored values, observable
instruments and gauges included, until it restarts or the pool leaves its roster. The case is rare and touches only the
exported values. Restart that replica to end it.

### Run a pool from the release image

Start every pool from the image of the release, never from a hand-built host. A pool process and the backend should be
the same build, and the build identity is the informational version and the source identity described in [builds that
meet in a pool](../plugins.md#builds-that-meet-in-a-pool). A released image has its own version. The sources of
`Reeve.PluginHost` are not in the identity, because hashing them into a project the host references would change the
build order. Two pool processes of one version that differ only there are therefore admitted as one build, and a
hand-built pool process with stale host code runs against a backend of the same version string.

### Stopping a pool that does not exit

If you find a pool still running after its stop began, stop and start it on its card in the Pools tab. The container's
stop timeout then ends the process.

After its stop begins, a pool process ends within 25 s whatever its plugins do, through `Environment.Exit`. The one
exception is a `ProcessExit` handler of a .NET plugin, which runs inside `Environment.Exit`: a handler that never
returns keeps the process alive. Nothing asks it to stop and it does not exit, so the workload provider does not
restart it either. Such a handler is a defect of the plugin, and the case is rare.

### Workflow scripts run with full trust

Treat the `workflows.scripting` permission as deploy access to the host, and never feed untrusted input into a script.
The C# scripting block, provided by the plugin `csharp-script`, compiles and runs user code in that plugin's pool with
the pool's privileges and the script host's access as the workflow owner. The permission is Administrator-only, and it
is checked when a workflow is authored and again when it runs against the workflow's owner. It is the whole safeguard:
a sandbox is not achievable in process, because reflection defeats any allowlist.

### The Docker socket gives the backend control of the host

On Compose the backend holds the Docker socket, through the overlay `docker-compose.docker-workloads.yml` that
`setup.sh` turns on, so that Reeve can run pools and plugin containers for you. Pools, and so plugins and workflow
scripts, do not get the socket. With Docker in its default mode, anyone who controls the backend process is root on the
host: a read-only mount does not restrict the API, and a socket proxy cannot filter the container-create body the
provider needs.

To narrow that, choose rootless Docker or Podman, the Manual provider without the overlay, the Kubernetes provider, or
a dedicated virtual machine. The options are compared in [the Docker socket](plugin-trust.md#the-docker-socket).

## Network reach

### Camera and media clients reach internal addresses

Treat a camera plugin as able to reach anything the backend can reach, and choose who may install one accordingly. The
clients of the camera proxy and the media plane exist to reach in-cluster addresses, which the SSRF guard blocks at
connect time, so they are built without it (see [network egress](network-egress.md#clients-that-do-not-use-the-guard)).
A plugin that controls its camera origin can therefore make the backend send requests to internal addresses. The
plugin's grant model limits who can install such a plugin, the clients never follow redirects, and the media plane's
address is derived from the workload Reeve deployed for it, never from a plugin.

### Private-host allowlist entries open every port

An entry on the private-host allowlist matches the host only; a port written on it is ignored. Naming a
private host opens all of its ports to every caller of the guard. Unblocking a private
address from the block log asks for confirmation, because it is the usual pivot of a server-side request
forgery.

### A plugin reaches every LAN address its grant names, including the Reeve host's own

A service on your network that must stay out of plugins' reach needs its own authentication or a network policy. A
plugin reaches private LAN addresses (RFC 1918, `fc00::/7`, `fec0::/10`) through any host it is granted, because that
is where smart home devices live. A plugin granted `"*"` therefore reaches every LAN address: the backend's own pod or
container address, the node, the Docker bridge gateway, and every in-cluster Service and pod. A granted public name
whose DNS later answers with a LAN address reaches that address too. Loopback, link-local, carrier-grade NAT, multicast
and the unspecified addresses stay closed. `Plugins:Egress:LanOnlyThroughOwnerAddresses` also refuses a LAN address
reached through a fixed manifest name, but not through `"*"` (see [network
egress](network-egress.md#plugin-egress-to-the-lan)).

### Set the trusted networks to your proxy

Set the trusted networks to the proxy's address or narrowest subnet, and keep the backend unreachable except through
the proxy. With forwarded headers on and no trust list, the backend trusts loopback and the private ranges, because the
in-cluster ingress and the Compose proxy both sit in a private range whose exact subnet the deployment cannot know.
Under that default, anything on a private network that reaches the backend without going through the proxy can name the
address it is counted as, and spread password guesses over invented addresses. See [forwarded
headers](authentication.md#forwarded-headers-and-trusted-networks).

### Failed sign-ins are counted per address

Reeve blocks the address that wrong passwords come from and never the account, so nobody can lock another person's
password sign-in by guessing. That depends on Reeve seeing the client's address, so check that your proxy chain passes
it on. When the chain does not reach the client (an untrusted proxy, an uncounted hop, a TCP proxy without PROXY
protocol), every client counts as a proxy's address, and a few wrong passwords from anyone block sign-in for everyone
behind it. An IPv6 client counts per /64, so a holder of a /56 or /48 delegation has 256 or 65,536 budgets. More than
`Auth:Lockout:MaxAttempts` correct sign-ins racing from one address can briefly see 429. See [the failed-login
lock](authentication.md#timing-and-the-failed-login-lock).

### Authenticator codes are counted per account

Wrong authenticator codes at sign-in are counted per account, `Auth:Lockout:MaxAttempts` per window on each replica, so
somebody who has the password gets no more tries by using many addresses. Without the count, they could try about 50
codes a minute from each address. They can still spend that budget every window and keep authenticator-code sign-in
refused with 429 for that account. Backup codes and passkeys still sign in, and setting a new password stops the
attacker's supply of challenges. See [the failed-login lock](authentication.md#timing-and-the-failed-login-lock).

### The workload handshake limit is per replica

Failed workload handshakes are limited per source on each replica, in memory, because the limit protects that replica's
own token and crypto work. Workload tokens are 256-bit random values, so the limit guards resources, not guessability.
A source that spreads attempts over N replicas gets N times the budget. The limiter tracks at most 10,000 source
windows and evicts the soonest-expiring one beyond that.

## Identity and sessions

### Administrator password sign-in is for the time the provider is down

Turn `Authentication:Oidc:AdministratorPasswordSignIn` on when the identity provider is down, and off again once it is
back. It is off by default. While it is on and local login is disabled, an account with the Administrator role may sign
in with its password. The answers differ between administrators and everyone else, so anyone who can reach the login
page can list the administrator names, and someone holding an administrator's password but not their identity-provider
session gets past the provider. Every start logs a warning and every use is audited as
`auth.login.administrator_password_used`. See [local sign-in and the administrator
password](authentication.md#local-sign-in-and-the-administrator-password).

### The built-in administrator keeps its role

With roles taken from the identity provider, role sync always keeps Administrator on the built-in administrator, so a
mistyped claim or a changed group at the provider cannot demote it. Removing the linked person from the provider's admin group
therefore changes nothing for that account; the sync logs a warning each time. To revoke the access, disable the
identity at the provider, or sign in as the built-in administrator, unlink the identity and rotate the password.

### How the phone's sign-in hand-off is protected

The native OIDC sign-in returns to the app through a custom URI scheme, which any installed app may also register. The
returned value is a one-time hand-off that is useless without a verifier that never leaves the app's process, so an
intercepting app gains nothing it can redeem. Safety rests entirely on that verifier. An Android App Link would tie the
return to one app, but it needs the deployment's host at build time, and every self-hosted deployment has a host of its
own.

### Watch the log for a lapsed signing certificate

When a provider's signing certificate lapses, sign-in keeps working and the backend logs a warning. That log line is the
only notice, so watch for it, and rotate the certificate at the provider when it appears.

### Check the WebAuthn origins when every passkey fails

If every passkey sign-in fails, compare the refused origin named in the log with the origins you configured. The
WebAuthn configuration validators are narrow so that a half-configured host still boots. An origin typed wrongly in a
way that is not detectably malformed therefore passes start-up and surfaces only at sign-in.

### Give a personal access token a narrow scope

Request the narrowest scope that does the job, a device filter and a CIDR allowlist when you issue a token. Its
capability ceiling admits the whole permission catalogue, so a token's reach is its own scope intersected with its
owner's current permissions, and an administrator who issues a token with a wide scope issues an administrator
credential for scripts. A device filter does not narrow an automation run, a scene that bypasses its executor's
permissions or utility meter totals, and it [stops the token from authoring](authorization.md#personal-access-tokens) automations and
helpers. Tokens cannot manage tokens, clear a second factor, or use any session-only surface. See
[personal access tokens](authorization.md#personal-access-tokens).

### Serve Reeve over HTTPS

Serve Reeve over HTTPS, and do not run untrusted web applications on the same host or a sibling subdomain. The backend
refuses a session-authenticated write or realtime connection that the browser marks as sent by another site. It can do
so when the browser sends `Sec-Fetch-Site`, and browsers send it only to secure origins (HTTPS or `localhost`). On a
plain-HTTP address, such as a LAN IP, a page on another port of the same host, or any other same-site page, can still
send writes with the user's session; `SameSite=Lax` stops only cross-site ones. A request without the header is let
through, because the phone app, scripts and older browsers send none. See [requests another site sends with the
session](authentication.md#requests-another-site-sends-with-the-session).

### A replica cut off from the database keeps the last rights it loaded

Stop a replica that is cut off when a removal of rights must take effect at once. Rights are decided from a state each
replica holds in memory ([configuration writes](../cluster.md#configuration-writes)). A replica that the message of a
change does not reach honours the earlier rights until the sender reaches it or leaves the cluster. So does every
replica after a change made directly in the database, until the next change of rights or its restart. A replica that
cannot reach the database honours the last ones it loaded for as long as the cut lasts, and it stays in the load
balancer. The other replicas take it out of the cluster after two to two and a half minutes, which does not stop it from answering its
own clients.

### What a time window covers

A per-user time window restricts device control and device history. Analytics series and utility metering stay visible
outside the window, because they record what already happened, and realtime device pushes reach the device's audience
without applying windows. So do the pushed values of a helper attached to a device, although `GET /api/helpers` applies
the windows. A user outside their window can still watch a device's state, and the value of its helpers, change on an
open screen. To hide a device from somebody altogether, use the hidden override instead of a window.

### Attach a helper that summarises a restricted device

A helper attached to a device follows the reader's access to that device: hidden when the device is hidden from the
user, read-only when the user may only view it. If an expression helper summarises a restricted device, attach it to
that device, or keep such expressions out of a household with per-device restrictions. The devices an expression reads
do not filter it, because that would mean evaluating every expression's dependencies per reader. A user with
`dashboards.view` therefore sees the value, expression and dependency list of an unattached helper even when one of
those devices is hidden from them. See [helpers](../../reference/helpers.md#api-and-permissions).

### Viewing geofences shows their centres

Remove `geofences.view` from any role whose holders should not learn the home's location. The home's coordinates are
hidden from callers without `locations.view` or `home.manage`, but `geofences.view` (held by the default Read-only
Viewer role, among others) lists every geofence with its centre and radius, which is the data the feature works with. A
geofence is often drawn on the house, so a viewer can tell where the home is.

## Plugin supply chain

### How an indexed version is anchored

Turn on signature enforcement (`Plugins:RequireSignature`) if you install versions older than the one an index lists:
for those, the signature is what vouches for the files.

The index document is fetched over HTTPS and names the manifest digest of the version it lists for each OCI plugin and
widget. For a repository the index owns, that version is the newest one the host offers: a newer tag is not recorded,
offered as latest or auto-updated until the index lists it, and a release recorded earlier above it is withdrawn. A tag
that is not a version (`latest`, `stable`) or that spells a listed version differently (`1.2.00`, `1.2`, `1.2.0+build`
for `1.2.0`) is not offered either, and its recorded release is withdrawn. A widget pulls exactly the listed version;
when the registry has no tag for it, the sync fails and the cached widget stays. An index version that no OCI tag can
carry, one that is not a semantic version (`nightly`, `2026.11.20.1`) or one with build metadata (`1.2.0+build`, since
a tag cannot hold `+`), fails the sync of the repository it names: nothing is offered or pulled, releases recorded
earlier and the cached widget stay, and the repository shows the listing as its sync error. The listed version is
refused, and its recorded release withdrawn, when the registry serves a manifest with a different digest; the
manifest's config blob and layer are checked against the digests it declares. Older versions of the same repository are
anchored only in the registry's own manifest, so their integrity rests on signature enforcement. The publisher key an
index advertises is only ever a proposal the operator must accept.

### Consent for a privileged workload covers its later images

Approve a privileged workload only from a publisher you trust with the images that follow, because the consent is for
the workload's profile. The workload image digest is not a consent axis: a new build of an already-consented privileged
plugin's workload applies on update with no acknowledgement, and the change shows afterwards in the informational note
and the audit trail. Asking per digest would require an acknowledgement on every release of every privileged plugin.

## Data at rest and the audit trail

### Protect the audit trail with database access

Keep database write access to the backend and the operators, and keep backups that a database writer cannot alter. The
audit trail is evidence for an investigation, not a tamper-proof ledger: its rows have no append-only constraint and no
hash chain, so anyone with write access to the database can rewrite history undetectably.

### Open an audit export before you file it

Check the content of an exported file, not only that a download happened. The audit export sends its attachment headers
before the permission check, so a refused export arrives as a downloadable file containing the refusal, and a failure
mid-stream leaves a truncated file that looks complete.

### A database backup carries the key ring

Wrap the key ring with an external KEK, and protect backups as you protect the secrets. The data-protection keys live
in the same database as the ciphertexts they protect, so a restored database is readable straight away, and so is a
backup in the wrong hands: it decrypts its own secrets. Backups taken before the ring was wrapped still hold plaintext
keys.

### Who may edit a workflow may redirect its secrets

Grant workflow editing only to users you trust with every credential the workflow holds. Changing an `HttpRequest`
node's URL while keeping its protected header sends the stored secret to the new address, and editing the workflow
needs no `secrets.bind`. A rollback or auto-publish save that commits and then fails can leave the references it bound
without an audit row.

### Choose strong bootstrap secrets

Choose strong signing keys and a strong initial administrator password before the first start;
`deploy/scripts/bootstrap-secrets.sh` generates random ones for Docker Compose. The backend checks the signing keys for
presence and a minimum length of 32 characters, and the password for presence only. It has no weak-value blocklist, and
no example values ship.

### Revocation and a private CA

Certificates accepted through `Tls__TrustedCaCertificates` are not checked for revocation. A plugin that checks a
certificate with `IHostTlsTrust`, an MQTT broker's for example, therefore accepts a revoked certificate issued by a
listed CA. If a key of such a certificate may have leaked, issue from a new CA, list that one instead and restart the
backend.

### Keep Matter media tickets short-lived

A media ticket the Matter bridge redeems lives for 120 seconds by default (`MediaTicketLifetimeSeconds` in the bridge
configuration). Keep that lifetime short: a ticket is not single-use and cannot be revoked before it expires, so anyone
who holds a ticket and the bridge's workload token can replay it inside that window. The ticket is verified against the
shared key ring, so any replica redeems what another issued.

### A commissioned Matter fabric acts with the bridge's full identity

Run several bridge identities when controllers should reach different devices, and expose to each only the devices its
controllers should reach. A Matter fabric carries no user signal, so every controller commissioned onto a bridge can
actuate every device that bridge identity exposes. One bridge cannot separate fabrics or users from each other.

### Quantum-resistant key exchange, and what still uses elliptic curves

Offer the hybrid key exchange at the edge and in PostgreSQL's `ssl_groups`
([requirements](../../operations/requirements.md)), and run plugins whose adapters are built against SDK 1.9.0 or
later. Most of Reeve's TLS already agrees on a hybrid key exchange that a future quantum computer cannot break ([key
exchange](network-egress.md#key-exchange)), and its tokens, key ring and envelopes are symmetric with 256-bit keys. A
secret a plugin seals to an adapter built against SDK 1.9.0 or later (`AdapterSecretEncryptor`) uses X-Wing, which
combines ML-KEM-768 with X25519. The following parts rest only on elliptic curves, which such a computer could break,
so traffic recorded today could be read then, or a signature forged:

- Camera WebRTC media. The media plane's DTLS (pion/dtls 3) has no ML-KEM.
- Matter. The specification fixes P-256 for commissioning, sessions and fabric certificates.
- A secret sealed to an adapter built against SDK 1.8 or earlier, such as the Bluetooth plugin's bindkeys: that
  adapter publishes an X25519 key, and `AdapterSecretEncryptor` seals to it with X25519 until the next SDK major.
- A PostgreSQL server whose `ssl_groups` stays at the default, an edge without the hybrid group, and Android 8 and 9,
  which have no TLS 1.3.

## Cameras

### Camera privacy and live streams

Check that a camera really stops streaming in privacy mode before relying on it, and restrict who may view a camera
that does not. The server refuses a camera's live snapshot while its privacy shutter is closed or livestream privacy is
on. The live transports open whatever the camera's privacy state: fragmented MP4 (MSE), the WebSocket stream, WebRTC,
and the stream the Matter bridge relays to a Matter controller. They rely on the camera honouring its own privacy mode
by stopping its media, which the viewer then treats as an outage ([camera
media](../camera-media.md#a-closed-privacy-shutter-withholds-the-still)). A camera that keeps streaming while it
reports privacy on is shown to every user who may view it. The web and phone camera panels play no live picture while
livestream privacy is on, but that is a client choice, not a server refusal, and a closed shutter does not stop them.

### What ends an open camera stream

When a removal must take effect at once, disable the viewer or revoke their sessions. An open live stream ends on a
revocation of the viewer's session or user, on a change to the viewer's override or time windows on that camera, and
when the time window it was opened in closes ([camera
media](../camera-media.md#access-is-checked-when-a-stream-opens-and-a-revocation-ends-it)). Other changes are seen only
when the stream is reopened: a new home time zone (the window's end is computed at open), a role change of the Matter
bridge's user, whose stream is indexed by user and has no session to purge, and an override or time window moved to
another device by a merge or a detach, which publishes no hint. A change committed between a stream's access check and
its registration can also miss the hint, and a hint the cluster bus loses reaches only the replica that published it:
the revalidation pass checks credentials, not device access, so nothing catches up on the other replicas. The hint does
not wait for the other replicas to load the access change, so a replica that has not loaded it yet can admit a reopen
under the old access, and nothing ends that stream later.

### Keep the remux API inside your network

The go2rtc remux's API (port 1984 of the media plane's workload) registers streams, serves stills and fMP4, and lists
every registered source. It is meant for the backend alone, so let only the backend reach it:

- **On Kubernetes** add a network policy of your own (the chart creates none; it takes effect only on a CNI that
  enforces NetworkPolicy) that admits only the backend to the control, signalling and remux ports, see [Network
  policy](../../operations/deployment.md#network-policy).
- **Under Docker** keep untrusted containers off the `reeve-workloads` network.
- **On the host network** keep 1984 to the backend with a host firewall.

The API asks every caller, loopback included, for the account `reeve` and the password Reeve generated for the plane, and
it serves only the routes the backend uses: `/api/streams`, `/api/frame.jpeg`, `/api/stream.mp4` and
`/api/ffmpeg/hardware`. The backend sends the account with every call. The network is the second layer, and it is worth
having, because the calls are plain HTTP and one password opens a lot. Without a rule of yours, the port is open to any
pod on Kubernetes, to any container on the `reeve-workloads` network under Docker (other workloads and the plugin pools
included), and, on the host network, to anything that reaches the host.

A caller who has the password can read every camera the remux carries and register sources of its own. That includes
`ffmpeg:` sources, the kind the backend registers: go2rtc then starts ffmpeg in the plane's container with the caller's
input (a URL fetched from the plane's network position, or a file or device the container can read) and extra ffmpeg
arguments of the caller's choosing, which can also make ffmpeg write files the container may write. go2rtc refuses
`exec:`, `echo:` and `expr:` sources and any source containing whitespace from its API, so a caller cannot start another
program. The source URLs it lists carry no password: the remux reads the plane anonymously from loopback. The same
password also opens the plane's control API, which can point a camera at any address and returns a camera's own password
when read, so give the control port the same rule.

## Mobile client

### Device names on the phone after sign-out

Before you hand a phone to somebody else, look over its Quick Settings tiles, widgets and pinned shortcuts. Sign-out
scrubs every surface the app can clear, and Android decides how fast some of them follow. Device Controls with no live
subscription, Quick Settings tile labels and launcher widget plates can show the previous user's device names until the
system rebinds them or opens a listening window. A pinned shortcut relabel that Android rate-limits leaves the old name
until the next scrub. Codes and values the app copied stay on the clipboard until sign-out, because a timed clear would
race a legitimate paste.

## Test images

### The E2E image is for tests only

Never deploy the E2E image: it exposes unauthenticated test routes. The image (`backend/Dockerfile`, target `e2e`) is
the production image plus `Reeve.Api.E2E.dll`. Run under the `E2E` environment, it maps a test controller that answers
anonymously (resetting tables, moving the clock, seeding rows) and serves stub binaries for plugin release-asset URLs.
The production image does not contain that assembly, and under `E2E` it refuses to start rather than run without it, so
no configuration gives a production install the test surface.

## Dashboards

### Two editors of one dashboard: the later save wins

Edit a shared dashboard from one place at a time. A dashboard save sends the whole definition and replaces the stored
one; there is no version check. When two people edit the same dashboard, or one person edits it in two tabs, the later
save silently overwrites the earlier one, with no conflict prompt. A personal dashboard's save also carries its tab
position, so a save from a tab opened before a tab reorder elsewhere puts that dashboard back where it was. A widget
re-pointed by a device merge and then overwritten by a stale editor shows the removed-device strip, so that loss is
visible.

## Operational notes

These entries are about running Reeve rather than about security. They explain figures, messages and short
interruptions that an administrator may meet.

- **One extra telemetry row after a restart, a hand-over or a change of sources.** The last stored values live in the
  memory of the replica that receives the reports, so the first reading of each series after a restart is stored even
  when it repeats the last row. The same holds when the replica that holds the device stops, for a source that was moved
  to another device, and for the remaining sources of a device that lost one. A meter that sums deltas counts such a
  row.
- **A discovery scan speaks for one replica.** It reports success when it completes on the replica that ran it; "scan
  completed" does not mean every device everywhere was looked for.
- **Inbound Matter bridge frames travel over the bus only.** A frame lost between replicas is not sent again, and the
  trace it leaves is a log line.
- **A debugged run can outlive its debugger.** A run whose replica stops or is lost goes on without it, past its
  breakpoints.
- **Workflow metrics leave suspensions out.** Their outcomes and durations are not counted.
- **A replica restart's outcome can be ambiguous.** `503 REPLICA_NO_ANSWER` is also the answer when the replica took the
  request and went down before its reply arrived.
- **A camera confidence floor the host cannot use is dropped.** The object-detection trigger then admits every
  detection, and only a log line says so.
- **A camera motion stretch is announced once per hour.** A stretch longer than the one-hour edge claim is
  announced again.
- **A *Rejected* badge disappears on restart.** The badge lives in memory, and boot does not raise it again; the
  instance's health shows the refusal when its start meets it.
- **A flow's end hook runs on the replica that holds the flow.** If the replica that holds a flow stops, the flow ends
  without calling the plugin's end hook, and no notice is shown.
- **Matter exposure defaults to native device types.** Controllers that do not know the newer device types see
  those devices only when the optional fallback exposure is enabled.
- **The backend has to reach the gateway of every pool.** Every backend replica connects to the gateway port of every
  pool process itself, and nothing checks that in advance. A pool behind a firewall, a network policy or an unpublished
  port that keeps the backend out runs on its side and is unavailable on the backend's: its types and instances fail,
  and `plugin.pool_not_connected` is raised once that has lasted two minutes ([what "not connected"
  means](../../operations/plugin-pools.md#what-not-connected-means)).
- **Work that lives in one backend process ends with it.** A pooled instance belongs to no backend replica and keeps
  running when one dies. A workflow run, a wizard step, a live camera view, an open object storage transfer and an open
  egress connection belong to the replica that serves them: when it dies they end with an error, and nothing continues
  them on another replica. A command whose answer was lost is reported as timed out, because the plugin may have carried
  it out ([what an outage costs](../../operations/plugin-pools.md#what-an-outage-costs)).
- **The pool's memory holds what a plugin reports while no backend answers.** The pool keeps the newest state,
  availability and description of each device, at most 2,000 reports per instance, and sends them when a replica
  answers again. A button press or a ring in that time is lost, and so is everything kept when the pool process ends
  first.
- **A pooled plugin's object reads hold whole objects in the backend's memory.** A read is served to the pool in
  chunks of 256 KiB, but the backend loads the whole object first. A pooled
  binding can hold up to 64 reads open and each stays until its plugin finishes it or 2 minutes pass without a use,
  so the memory a pooled plugin can pin is up to 64 times the smaller of the storage's object size cap, which is 5 GiB
  by default for the filesystem and S3 backends, and about 2 GiB, the most one in-memory buffer holds. An object above
  that cannot be read at all. The loads in progress are not bounded per owner below the 64 concurrent host calls
  a replica accepts from one pool. The pin is in the backend replica, not in the pool process.
- **The last byte of a hinted S3 upload waits for the end of its source.** The S3 backend sends the last byte of a put that carries a size hint and is not sensitive only when the source has ended, so that an aborted upload stores nothing. A source that
  pauses before its end for longer than the object store allows an open request to stay idle fails the put.
- **A state handler of a pooled plugin has 30 seconds.** A handler of the device state feeds runs under that deadline
  in a pool and its token is cancelled when it passes, after which that update is dropped. A handler that ignores its
  token leaves one invocation running in the pool process for each update that passes its deadline. A handler that does
  not return holds nothing of the backend's: the handler and its queue run in the pool, a delivery is a one-way call
  that returns once the client has sent it, and the next update of that subscription is delivered when the deadline has
  passed.
- **A refusal kept for a pool outlives that pool's restart.** A plugin type that the pool
  refused at its first use stays refused after the pool's process restarts, though the operator may have repaired the
  pool's image or files directory. A refusal of the pool the type is assigned to withdraws the type's blocks, triggers
  and alert subscribers, and only a registration or the backend's boot adds them again, so dropping it with the pool's
  replica would bring the instances back without their parts. The refusal's text says what ends it: the type installed
  again or the backend's restart. Install the
  type again, the same version included, or restart the backend.

### Pool replicas

A [plugin pool](../../operations/plugin-pools.md) runs from 1 to 20 replicas ([a pool's
replicas](../../operations/plugin-pools.md#a-pools-replicas)). The cases below are rare or short, and unless an entry
says otherwise a pool gets over them without your help: the supervisor's sweep on the departure of a replica, or the
backend's ensure every 30 s, starts the instances again.

What holds for every pool, with one replica or several:

- **An instance can briefly run twice.** Orleans guarantees one activation of a grain only eventually, so while a
  replica is declared dead or replaced, the old and the new copy of an instance can both run for a moment, and both can
  act on a connection of the plugin's own. The same happens when a stop fails on the leaving replica while the
  successor starts on another. A [paused pool](#do-not-pause-a-pool-container) is the long form of this case.
- **An unplanned death loses state.** Instances of a replica that dies start again without the state they held in memory
  and without a drain. Only a graceful stop saves the drain ([when a replica
  dies](../../operations/plugin-pools.md#when-a-replica-dies)). A plugin keeps what must survive in its stores.
- **A long backend outage freezes a pool's membership.** The replicas of a pool join and leave through the backend, so
  while no backend answers, no dead replica is removed, its instances start nowhere else, and no new replica joins.
  Replicas that run keep running their instances, and one that restarts during the outage rejoins once a backend answers
  again: it starts its silo again by itself, at least every 30 seconds. Until then Reeve shows the pool as Degraded
  ("Health signal lost while running") and Kubernetes shows the pod as NotReady; neither restarts it, because the probe
  is a readiness probe only.
- **A replica on a revoked token ends on its next call.** The backend refuses a rotated or revoked token at once, except
  that a backend replica that has not loaded the change yet still lets a pool read its membership table and write its
  alive time. The clients of the backend refuse the certificate of a replica that still runs on it, but the process ends
  only when its next call to the backend is answered 401 (exit code 5). Each replica calls at least about once a minute,
  so until then the plugins of each old replica go on acting on their own connections, beside the copies a replica on
  the new token has started. A rotation replaces all replicas without a hand-over ([the token and its
  rotation](../../operations/plugin-pools.md#the-token-and-its-rotation)). The replicas of a deleted pool end the same
  way, because the delete revokes the token first.
- **A .NET plugin that crashes its process takes the pool's replicas down one after another.** A native plugin ends its
  own process only. The instance of a .NET plugin starts again on a surviving replica and can end that one too, with
  every other instance there. A crash during the start is held back by the growing delay between start attempts, which
  also holds back the instances that were starting beside it, at most 15 minutes at a time. A crash after a successful
  start is not held back: only the workload provider's restart delay slows it. Disable the instance that crashes, then
  disable and enable an instance that still waits to end its delay, and give a plugin you do not trust to stay up a
  pool of its own.

What comes with several replicas:

- **Statics are per process.** The static fields of a plugin type, and whatever else it keeps for the whole process,
  exist once on each replica, and instances of the type can run on different ones. A plugin that needs exactly one
  process of its code gets a pool of its own with a replica count of 1.
- **Instances are not evened out by themselves.** An instance stays on its replica until that replica stops, the instance
  is stopped and started, or someone
  [spreads the plugins](../../operations/plugin-pools.md#spreading-the-plugins-over-the-replicas)
  ([where an instance runs](../../operations/plugin-pools.md#where-an-instance-runs)).
- **A running flow or block step fails once when its replica stops.** A step is not moved. A flow step asks the user to
  submit it again, and a workflow block fails with `plugin-pool-lost`, which the workflow's retry rule covers.
- **A hand-over can be lost.** A leaving replica waits at most 13 s of its 18 s for the moves. An instance whose move is
  still in flight when the budget runs out ends as after a death. One that is still starting when the last move ends is
  not moved.
- **A start can reach a replica that is leaving.** The start breaks when that replica is gone: one that a backend's
  ensure causes during the moves, or, in a pool of three or more replicas, one that the supervisor sends on arrival from
  a replica that still has the instance's old address cached. The supervisor then stops the instance and starts it again
  at once, with its drain kept.
- **A host call can lose its reply at the end of a stop.** This concerns a call that still runs in a type scope after the
  replica has announced its stop, from a running flow step or from plugin code while the scope is disposed. The stop
  then lasts until its 18 s run out.
- **Several replicas that stop at once can pick one another.** When the replica count is lowered, an instance can arrive
  on a replica that is stopping too. It stays stopped until the departure of that replica starts a sweep.

What comes with replicas of two builds, as during a rolling update:

- **A call between two builds may fail.** There is no version negotiation. The caller or the next ensure repeats the
  call ([builds that meet in a pool](../plugins.md#builds-that-meet-in-a-pool)).
- **A verdict of the other build can be kept.** The backend knows the builds of a pool from a view of the membership
  that is up to 2 s old. A describe of a plugin type that a replica of the new build answers just as the rollout
  begins, or one of the old build just as it ends, is judged as the answer of a pool of one build, and a refusal in it
  is kept. It does harm only when the two builds judge the plugin differently: the instance then stays Refused ("does
  not match its manifest") after the upgrade, until its next configuration write or a restart. Restart the instance; do
  not reinstall the plugin.
