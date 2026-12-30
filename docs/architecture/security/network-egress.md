# Network egress

The platform's outbound requests (webhooks, integration calls, plugin HTTP, workflow script requests, repository
fetches) pass through one shared guard, and the [few clients that connect directly](#clients-that-do-not-use-the-guard)
are listed below. This page explains what the guard refuses, how an operator opens an address on purpose, and where a
network policy takes over. The contributor rule is [every outbound client is
guarded](../constraints.md#every-outbound-client-is-guarded).

## What the guard refuses

Deny-by-default, in this order:

1. **Non-HTTP(S) schemes.**
2. **URLs carrying embedded credentials.**
3. **Private destinations, checked at TCP connect time after DNS resolution**: loopback, unspecified,
   link-local, cloud-metadata, carrier-grade-NAT, multicast and broadcast, RFC 1918, unique-local, site-local and the
   reserved `240.0.0.0/4` ranges. An address is
   judged by its bits: a zone index (`::1%1`) is dropped, and an IPv6 form that embeds an IPv4 address
   (IPv4-mapped, IPv4-compatible, NAT64 `64:ff9b::/96` and `64:ff9b:1::/96`, 6to4 `2002::/16`) is judged as
   that IPv4 address, so a private IPv4 address cannot be smuggled in by wrapping it. Other network-specific
   NAT64 prefixes, including the /48, /56 and /64 layouts inside `64:ff9b:1::/48`, are not recognised: such an
   address is judged as the IPv6 address it is. Plugin egress
   follows its own address rule, in [plugin egress to the LAN](#plugin-egress-to-the-lan).

User- and admin-supplied URLs are also validated at the API boundary, the hostname checked against the live
operator allowlist first, so a hostile value is refused when it is saved rather than only when it is
dialled. Connect-time IP checking is the part that matters: a URL-time check alone is defeated by DNS
rebinding, because the name that resolved publicly at validation can resolve privately at connect.

While the operator allowlist holds a `Host` entry, the URL check also rejects every host that matches none of them.
`PrivateHost` and `IpAddress` entries open addresses at connect time and restrict nothing. Neither a `Host` nor a
`PrivateHost` entry opens a link-local or cloud-metadata address, for core clients or plugins; only an exact
`IpAddress` entry does. The built-in repository hosts (`github.com`, `gitlab.com`, `raw.githubusercontent.com`,
`ghcr.io`), the hosts added with `Repositories:AllowedHosts` and the registries listed in
`Repositories:PlainHttpRegistries` are exempt from the private-address block.

With `HTTP_PROXY`/`HTTPS_PROXY` set, core egress (webhooks, workflow HTTP, OIDC, blueprints, error reporting)
is checked against the proxy's address, not the target; the proxy then decides what is reachable, including
link-local metadata. Plugin egress ignores that proxy: a plugin's egress goes to the backend's own proxy
([egress of a pooled plugin](#egress-of-a-pooled-plugin)).

The OIDC back-channel (the discovery document, the signing keys and the token endpoint) is a guarded client
attributed as `core:oidc`, so a `jwks_uri` or `token_endpoint` that the provider's discovery document names is
checked at connect like the configured addresses. `Authentication:Oidc:AllowPrivateMetadata` opens LAN and loopback
addresses for this client only; link-local, cloud-metadata, carrier-grade-NAT, multicast and unspecified addresses
stay closed to it.

## The guarded handler

- Every guarded client carries an overall request timeout.
- The handler is pooled across workflow runs, webhooks and plugins, so it keeps no cookie jar
  (`UseCookies = false`): a `Set-Cookie` is never replayed to another caller. A caller's explicit `Cookie`
  header is sent as written.
- Only `Authorization` is stripped automatically on a redirect, so a client that sends a credential in any
  other header must disable automatic redirects.
- A block on any redirect hop is attributed to the caller. Connect-time blocks arrive wrapped in an
  `HttpRequestException`; boundary refusals arrive bare.
- An `SsrfBlockedException` message is safe to show to the caller. Its structured reason, host, port and
  resolved address are internal attribution only, and only the reason's name is persisted.

## Redirects

The inner handler never follows redirects automatically, for any method. A safe wrapper follows GET
3xx responses only; a non-GET 3xx is handed back raw and the caller decides whether to re-issue.

**The per-plugin host allowlist is re-checked at every hop.** A chain from an allowed host to another
allowed host to a disallowed one is refused at the second hop, even though the first two hops are
individually permitted.

A redirect from HTTPS to HTTP is not followed: the 3xx is handed back to the caller, so neither a credential
nor the response (an OIDC key set, a blueprint) travels in cleartext. A redirect is deny-by-default across a
host or port boundary: only an allow-list of safe headers is forwarded and everything else is dropped, so no
credential crosses. A hop inherits the redaction mark of the request that started the chain, because a handler below
the logging handler never passes back through it.

## The operator allowlist

The effective allowlist has one source, chosen when the host starts. By default it is the enabled database
rows, read per request, so a change takes effect without a restart; rows can be added, enabled, disabled,
annotated and deleted. When the deployment declares `Managed:Egress`, the allowlist is that section alone: the
rows are ignored, the interface lists the section's entries with the source `config`, and every write answers
409 `feature_managed` (a caller without `egress.manage` still receives 403). The section is polled and applied
without a restart on every replica; see [managed configuration](../../operations/managed-configuration.md).
Entries match case-insensitively, so unblocking `example.com` reuses an existing `Example.com` row,
and an update always advances its modification time, so a note-only change is stamped. Hosts the operator
allowlisted may resolve to private or loopback ranges at connect time; that is the escape hatch for
on-premises servers. A host entry never opens a link-local or cloud-metadata address, and for plugin egress it does
not open any of the always-closed networks; only an exact address entry (`IpAddress`) of the allowlist does. An `IpAddress` entry takes an exact address; a CIDR range is
refused.

A `Host` or `PrivateHost` entry is a [host pattern](#host-patterns). An entry that breaks the grammar is refused:
the panel answers 400 with the rule, and a `Managed:Egress` section that holds one is refused with a
`configuration.invalid` alert while the last valid list stays in force. A stored row the grammar no longer accepts
is skipped and admits nothing, but it still counts as a `Host` entry, so the list stays strict rather than opening.

Repository syncs and registry pulls follow `Repositories:AllowedHosts`
([configuration](../../operations/configuration.md#repository-hosts-and-registries)), not this list. Plugin, widget
and blueprint repository syncs, resource index syncs and OCI registry pulls are not checked against the `Host`
entries, so narrowing the list does not stop them; they still pass the connect-time address check. Adding a blueprint
or widget repository or a resource index is checked against the list: while it holds a `Host` entry, the repository's
host must match one.

An OCI registry reached over plain http never receives a repository token. Its token realm receives one only when the
realm is https and is on the registry's own host or on `Repositories:AllowedHosts`; a registry on https may name any
https realm.

Private-host entries **match host only**. A port suffix on such an entry is ignored: naming a host
opens every port on it. Do not write a port expecting it to narrow the grant.

Reading the allowlist and the block log needs `egress.view`; changing them needs `egress.manage`.

## Plugin egress to the LAN

Plugin egress through the vended HTTP client is checked once per resolved
address, after DNS, at TCP connect. The plugin's own host allowlist decides which names it may
dial; the address rule decides where those names may land:

| Address class | Ranges (IPv4-mapped forms included) | Plugin egress |
|---|---|---|
| Always closed | loopback `127.0.0.0/8`, `::1`; unspecified `0.0.0.0/8`, `::`; link-local `169.254.0.0/16`, `fe80::/10`; the cloud metadata addresses outside link-local (`192.0.0.192`, Azure `168.63.129.16`, AWS `fd00:ec2::254`, Google Cloud `fd20:ce::254`, Oracle Cloud `fd00:c1::a9fe:a9fe`, Akamai `fd00:a9fe:a9fe::1`); carrier-grade NAT `100.64.0.0/10`; multicast `224.0.0.0/4`, `ff00::/8`, and broadcast `255.255.255.255` | Refused, whatever the grant and the operator host lists say |
| LAN | RFC 1918 `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`; reserved `240.0.0.0/4`; unique-local `fc00::/7` other than the metadata addresses; deprecated site-local `fec0::/10` | Open for any granted host, unless the tightening below is on |
| Everything else | public addresses | Open for any granted host |

The only way through an always-closed address is an exact address entry (`IpAddress`) in the operator
allowlist. A host entry on the private-host list does not open it for plugins.

Of the Reeve host's own addresses only loopback is closed. The backend's pod or container address, the
node's address, the Docker bridge gateway on Compose, and every in-cluster Service and pod address are LAN
addresses: a plugin granted `"*"`, or a granted name that resolves there, reaches them. A service there that
must stay out of plugins' reach needs its own authentication or a network policy. The tightening below keeps
fixed manifest names off the LAN; it does not narrow a `"*"` grant.

The vended HTTP client of a plugin ignores the system proxy (`HTTP_PROXY`, `HTTPS_PROXY`), so the check always sees
the address that is actually dialled. A plugin's client uses only the backend's proxy, which dials the address
it checked. It does not negotiate HTTP/3; a plugin request for HTTP/3 is sent over HTTP/2 or HTTP/1.1.

The host has no MQTT client. A plugin that talks to a broker opens its own socket, which neither the host list nor
the address rule covers, like any raw socket.

**Tightening.** With `Plugins:Egress:LanOnlyThroughOwnerAddresses` on (off by default), a LAN address is
reached only when one of these admits it:

- the plugin's grant is `"*"`;
- the allowlist entry that admits the host was typed by the owner into an instance's configuration through a
  [config host token](../../reference/plugins.md#config-host-tokens), not fixed in the manifest;
- the host is on the operator's private-host list;
- the address is on the operator's address list.

A fixed manifest name that resolves to a LAN address is then refused, which closes DNS rebinding of a
public name onto the LAN. A refusal logs the resolved host and its address, never a configuration
value. The setting is in [configuration](../../operations/configuration.md#plugins).

### A plugin's OAuth token exchange

The host exchanges the authorization code of a plugin's OAuth step itself, through the plugin's egress. The token
endpoint has to be admitted by the hosts the plugin requests, the grant its configuration flow runs under (a
`config:` host token does not count, because the owner's values are not part of that grant): an
endpoint outside them is refused with `oauth_token_endpoint_not_granted` when the authorization URL is built, and
the callback refuses it again before dialling. The connect follows the address rule above, the POST is not
redirected, and a refusal is recorded in the blocked-egress log against the plugin type, with no instance, because the
pending instance is no plugin instance. The token refresh that follows runs on the core guard (`core:oauth-refresh`),
which closes every private address. It runs on the replica that holds the instance's sign-in grain, which reads the plugin's refresh
context from the plugin's instance in its pool, over the pool cluster's mutually authenticated connection.

## Egress of a pooled plugin

A plugin that runs in a [pool](../plugins.md#the-connection-of-a-pool) holds no sockets the backend
judges: the vended `IHttpEgress` client in the pool sends every request through a SOCKS5 proxy that the backend runs,
and the backend decides what that proxy reaches. The pool process performs no authorization. It asks the backend before
a dial only to choose the exception the plugin sees; the proxy enforces the grant and the address rule whatever the pool
asked.

### The proxy

Each replica runs one proxy, started with the host, with one listener. The listener exists only when the section
`Plugins:Pools:EgressProxy` is set (the chart sets the section on every backend pod,
listening on every address and advertised as the pod's own address, the Compose files set it to the service name of each
backend, and a developer's run sets a loopback address with the port 0). It listens on the configured address and port
and serves the [pools](../plugins.md#the-connection-of-a-pool). It speaks SOCKS5 `CONNECT` only, offers
username and password authentication only and never selects "no authentication", even when a client offers nothing else.
Another command is answered `CommandNotSupported`.

The user name is the subject id (format `N`): the instance id, or the subject id of a type scope. The two passwords
differ:

- **An instance.** The password is the pool id protected with ASP.NET data protection for that instance, so every
  replica can check it, and it stays the same over a restart of the instance. A replica that gets it serves the instance
  under the check of a host call: the instance is enabled, its type is not uninstalled and is assigned to the pool the
  password names. Any failure is answered and logged as wrong credentials. The instance is sent no proxy address: the
  pool asks for one at each request and takes the proxy of the live replica the instance's calls go to. While no replica
  is live, the request fails and is not sent.
- **A type scope.** The password is 32 random bytes, drawn at each open of the scope and kept in memory by the replica
  that opened it, so it is valid at that replica only. The scope is sent that replica's proxy: the advertised host and
  the port of the listener. The credentials stop authenticating when the scope is closed or its open fails or is
  cancelled.

The backend opens the credentials before it answers the spec of an instance or opens a scope in the pool, and sends them
with the connect timeout and the client's response buffer cap. The pool does not check a proxy address and resolves a
host name itself. When a scope ends, or when a replica drops the host services it keeps for an instance because its row,
its grant or its assignment changed, the connections opened with the credentials at that replica are closed. A binding
with an egress gate, on a host without the section, is refused before any credentials are made, with the code
`egress_proxy_not_configured` and the text "The plugin type '{type}' uses network egress and runs in the pool '{pool}',
but no egress proxy address is configured (Plugins:Pools:EgressProxy)."; a binding with no egress gate is sent no proxy
settings. The assignment of such a type to the pool and the reload of an instance of it are refused with the same code
before anything stops ([a move reports](../plugins.md#a-move-reports)).

A password crosses the pools' network in clear, as SOCKS5 username and password authentication does, and so do every
destination host name and port and the whole request and answer of a plain-HTTP target (TLS on the pool's gateway URL
does not cover this port); it protects one instance or scope and its allowlist, not the backend, and the port is to be
reachable from the pools' network only ([security
boundaries](known-limitations.md#the-egress-proxy-and-a-plugins-own-sockets)).

The section has three keys, which are set together or not at all: `Plugins:Pools:EgressProxy:ListenAddress`,
`Plugins:Pools:EgressProxy:Port` and `Plugins:Pools:EgressProxy:AdvertisedHost`. `ListenAddress` is an IP address
literal such as `0.0.0.0`, with no brackets and no port; an IPv4 address is four decimal numbers without leading zeros.
`Port` is 1 to 65535, and is both the listen port and the port the pools dial; the port 0, which lets the system choose
a port that is then advertised, is accepted only with a loopback `ListenAddress`. `AdvertisedHost` is a host name or an
IP address literal of at most 253 characters, and a bracketed IPv6 literal such as `[::1]` is accepted. A partial or
invalid section stops the backend at start with a message that names the key, as every option of `Plugins:Pools` does. A
bind that fails stops the start of the host with one message that names `Plugins:Pools:EgressProxy:ListenAddress`,
`Plugins:Pools:EgressProxy:Port`, the address and the socket error. A
multi-replica host takes the section on every replica, each advertising its own address, because a scope dials the
replica that opened it and an instance any live one. A host without the section refuses a type whose effective grant
includes `http.outbound` in such a pool (`egress_proxy_not_configured`). The options are read once, so a change needs a
restart.

A connection is judged in this order, and the first failure ends it:

1. The pending-handshake limit: past it the connection is closed at once. A connection holds its place until its
   request has been read and the binding's connection limit has admitted it.
2. The method: a client that offers no username and password method is answered "no acceptable method" and closed.
3. The credentials: wrong ones are answered with a failure, closed, and logged as a warning that names the listener's
   end point, no binding and no secret.
4. The command: anything but `CONNECT` is `CommandNotSupported`.
5. The binding's connection limit.
6. The grant: the host and port of the request against the binding's granted hosts. A host outside it is
   `NotAllowed` and is recorded as blocked egress with the reason `PluginHostNotAllowlisted`.
7. The binding's dial limit and then the address check and the dial, by the shared guard: the name is resolved once, in
   the backend, and the guard dials the addresses it checked. A request that finds the binding with 32 dials in progress
   is answered `GeneralFailure` without a dial. An address literal is never resolved. A closed address is `NotAllowed`
   and is recorded with the guard's reason, such as `BlockedPrivateIp`. The address rule is the one in [plugin egress to
   the LAN](#plugin-egress-to-the-lan).
8. The relay, in both directions.

The pool never resolves a name it sends to the proxy, though it resolves the proxy's own host name when that is a name;
a name that resolves differently in the pool and in the
backend cannot lead the dial somewhere the guard did not check. The request parser refuses a domain that is an IP
address, a domain with a character outside `A-Z`, `a-z`, `0-9`, `.`, `_` and `-`, and port 0; the connection is
closed without a reply, as for any other protocol error.

### Limits

- 256 open connections per binding. The connection past it is answered `GeneralFailure`.
- 32 dials in progress per binding (`PoolEgressLimits.MaxDialsPerInstance`). The request past it is answered
  `GeneralFailure` without a dial, and the place returns when a dial ends, whatever its outcome. The backend warns
  once per saturation.
- 128 handshakes in progress, counted for all the bindings together and before authentication. The connection past it is
  closed at once. The listener also counts them per source address (`PoolEgressLimits.PendingPerSource`, 64; an IPv6
  source by its /64 prefix): a source that holds all of its own places has its next connection closed at once, not
  delayed, and the other sources are admitted until the 128 are held. The places are counted per source address, so
  pools that reach the listener from one address share its 64, and a few sources together can fill its 128. A place is
  held until the client's request has been read and the binding's connection limit has admitted it; the dial and the
  reply hold none.
- A handshake has 10 s until the client's request has been read. The dial then has the connect timeout
  (`SsrfGuard:ConnectTimeout`, 10 s by default) and the reply 10 s more, so a connection can take 30 s from accept to
  relay by default. The connect timeout of the client in the pool is the same value and starts first. A target that does
  not answer in time therefore ends the client's wait first. In every pool the plugin gets an
  `OperationCanceledException` whose inner exception is a `TimeoutException`, not an `HttpRequestException`; a host that
  the proxy answers as unreachable is an `HttpRequestException`. When the client gives up first, the proxy's dial may
  still complete: the backend then writes the success reply to a client that has gone, logs the closed connection with 0
  bytes sent and 0 bytes received, and clears an open `egress.denied` alert for that host and port.
- A relay has TCP keepalive on both sockets (60 s idle, a probe every 10 s, 6 probes) and no idle timeout. It ends when
  both sides have closed (a close by one side is passed on as a half-close), when either side resets, when the binding
  is unbound, and when the host stops.
- The per-binding limits apply to each binding, and nothing counts bindings per type. An instance, a workflow run that
  executed a block of the type, the alert subscriber and a flow step in flight each hold a binding of their own, so a
  type with many of them can hold as many connections and dials as its bindings allow together. Nothing limits how many
  bindings a type holds at once, so N workflow runs that executed one of its blocks hold up to N × 256 connections
  together; what bounds them all is the backend process's limit on open files, because every relay holds two sockets of
  the backend ([security boundaries](known-limitations.md#the-egress-proxy-and-a-plugins-own-sockets)).

A client sees these replies: `NotAllowed` for a host outside the grant and for a blocked address, `GeneralFailure` for a
binding that is unbound or at its limit, `HostUnreachable` for a name that does not resolve, a connect timeout and any
other socket error, `ConnectionRefused`, `NetworkUnreachable` and `CommandNotSupported`. A connection closed without a
reply is a handshake that timed out, a refused pending limit, a protocol error, a binding that is unbound during the
dial and a host that stops.

### What the log holds

The backend vouches for the lines it writes itself. A line about one binding is written under the logger category
`Plugin.{plugin type id}.{id}`, where the id (in format `N`) is the one the binding's host services were built for: an
instance's id for an instance. The binding is identified by that category, not by the message. The lines are these:

| Level | Message | When |
|---|---|---|
| Information | `Plugin connection {Host}:{Port} closed after {DurationMs}ms, {BytesSent} bytes sent, {BytesReceived} bytes received` | A relayed connection ends. Under the binding's category. |
| Warning | `Plugin '{PluginTypeId}' egress to host {Host} denied: not on the granted network allowlist.` | A host outside the grant is refused, at the admission question and at the proxy. Under the binding's category. |
| Warning | `[SSRF guard] Blocked egress to {Host} ({Address}).` | The guard closes an address. Under the guard's category. |
| Information | `The egress proxy listens on {EndPoint}; pools are told to dial {Host}:{Port}.` | The listener is bound, once at start. Nothing is logged when the section is absent. |
| Warning | `A SOCKS5 client presented credentials that match no running binding on {EndPoint}; {Count} since the previous line.` | The credentials are wrong. At most one line per 60 s, and the first attempt writes at once; `{Count}` is the number of such attempts since the previous line. It names the listener's end point, no binding and no secret. |
| Warning | `The egress proxy on {EndPoint} is refusing connections: {Limit} handshakes are pending` | The pending-handshake limit refuses connections. At most one line per 60 s, whichever of the three refusing lines it would be, and the first refusal writes at once. |
| Warning | `The egress proxy on {EndPoint} is refusing connections from {Source}: {Limit} handshakes are pending from it` | The listener refuses a connection because its source address holds all of its own places ([the limits](#limits)); the same line budget. |
| Warning | `The binding subject {SubjectId:N} reached its limit of {Limit} egress dials in progress; a request was refused.` | A binding subject has 32 dials in progress and a further request was refused. Once per saturation: the line is written again after a dial ends and the limit is reached again. |
| Warning | `The egress proxy on {EndPoint} is refusing connections: {Limit} handshakes are pending, {Held} of them held by authenticated connections of session {Session}` | The same refusal, when authenticated connections that sent no request hold places; it names the session that holds most, which for a pooled plugin is the grant's subject id: an instance id, or the subject id of a type scope. |
| Warning | `The binding subject {SubjectId:N} reached its limit of {Limit} open egress connections; a connection was refused.` | A binding subject reaches its connection limit, once per saturation. |
| Warning | `The SOCKS5 server on {EndPoint} failed to accept a connection and tries again.` | An accept fails and the listener accepts again. |
| Critical | `The egress proxy on {EndPoint} stopped accepting connections` | Accepting failed for good on that listener. Pooled egress through it is dead until the replica restarts. |
| Error | `A SOCKS5 connection failed unexpectedly and was closed.` | A connection failed in a way the proxy does not expect. |

The lines without a binding category are written under the category of the proxy
(`Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressProxy`); the lines that carry `{EndPoint}` name the end point of
the listener, its address and port. A dial that fails with a socket error or times out is not logged by the backend. A
name the DNS lookup fails for (`HostNotFound`) is not recorded as blocked egress; a lookup that answers no address is
recorded with `DnsUnresolvable`.

The blocked-egress rows and the `egress.denied` alerts of a pooled plugin come from the backend's own checks: the
`host.egress.admit` answer, the proxy's grant check and the guard. An alert is cleared by the next successful connect
to that host and port through the proxy, once the success reply has been written.

The plugin process reports the rest for a .NET plugin. The binding's log, written in the pool's own log, holds a line per request that completed or failed, none for one
that the plugin's own timeout or cancellation ended, and every such line ends with "(reported by the plugin process)":
the backend does not check them, and a plugin process that lies can write any of them. Nothing of the proxy's accounting
depends on them. A request that completed is written as `Plugin HTTP {Method} {Host}{Path} -> {Status} in {DurationMs}ms
(reported by the plugin process)` at Information, with the redacted path, and one that failed as `Plugin HTTP {Method}
{Host}{Path} failed ({Error}) after {DurationMs}ms (reported by the plugin process)` at Warning, where the error is the
exception's type name. Two more Warning lines of the pool process name the proxy by host and port, and never carry a
credential: `Plugin HTTP {Method} {Host}{Path} failed (the egress proxy {Proxy} cannot be reached: {Error}) after
{DurationMs}ms (reported by the plugin process)` when the request failed because the pool could not connect to the proxy
or resolve its name; and `Plugin HTTP {Method} {Host}{Path} failed (timed out: the egress proxy {Proxy} or the target
did not answer) after {DurationMs}ms (reported by the plugin process)` for a timeout that is not the caller's own
cancellation. Both lines are written in every pool. The timeout line covers a silent TCP connect and a silent TLS
handshake, not a proxy that accepts the connection and then holds its SOCKS reply, which keeps the line of a failed
request. A proxy whose port drops packets therefore shows as the timeout line in the pool and as the plugin's own
timeout, and the line cannot say which side did not answer. The line is written only when the connect timeout
(`SsrfGuard:ConnectTimeout`, 10 s by default) ends the request: a plugin whose own request timeout, such as
`HttpClient.Timeout`, is not longer than the connect timeout leaves no line in the binding's log at all, only its own
timeout, and a request the plugin cancels itself leaves none either.

### A native plugin brings its own client

The host vends no HTTP client to a [native plugin](../plugins.md#a-native-plugin-runs-in-a-process-of-its-own). It gives
the plugin what its own client needs: the address of the proxy with the user name and password of the binding
(`egress.proxy`) and the operator's listed roots (`tls.trust`). The proxy enforces the grant and the address rule on
these requests as on any other, and it records what it refuses. The request lines above, the question before a dial and
the verdicts on certificates come from the vended client, so for a native plugin they exist only as far as the plugin
logs and reports them. As with a .NET plugin, nothing makes it use the proxy: a socket it opens directly reaches any
address and any port the pool's container reaches.

### Admission before a dial

Before a request leaves the pool, the pool asks `host.egress.admit` whether the binding's grant admits the host and
port. A yes is remembered for that host and port, up to 1024 of them per binding; a no is asked again every time and
recorded as blocked egress every time. A refused request throws `PluginEgressNotAllowedException` in the plugin before
any connection is made. A redirect is a new request and passes the same admission; a host and port not yet admitted is
asked. The question has a deadline of 30 s. A question that cannot be answered (the backend busy, the deadline, the
session ended) fails the request with an `HttpRequestException` that carries the failure as its inner exception, and
nothing is remembered.

### TLS in the pool

TLS runs end to end in the pool process: the proxy relays the encrypted bytes and sees no certificate. The pool
validates the server certificate with the system roots and then, when the failure is a chain error, with the roots the
operator listed in `Tls__TrustedCaCertificates`. It fetches the listed roots from the backend on first need with
`host.tls.roots` (5 s deadline, on the thread that validates the handshake) and keeps them for the life of the binding.
The backend itself reads the list once per process, so a pooled binding fetches the list once and keeps it; a change to
the list needs a backend restart, as for every other client. A fetch that fails counts as untrusted: what the list would
vouch for is refused until a later validation fetches again. The certificate pin that applies follows the TLS host name,
which follows a `Host` header the plugin sets; the grant check and the dial follow the URI. With a `Host` header that
names a host other than the URI's, no TLS report is sent unless the header's name is itself a host the binding has used
over TLS. A client with pins belongs to the plugin and outlives the binding's host services; its connections fail once
the binding's credentials are refused. The pool process resumes no TLS session.

The pool reports verdicts so that the operator sees the alerts of the TLS policy. A rejection goes to the
backend with `host.tls.rejected` and raises `tls.certificate_rejected`; a later acceptance goes with `host.tls.accepted`
and clears it. The pool queues at most 64 reports per binding and drops a report that finds the queue full. A rejection
is queued every time. An acceptance is queued once per host and port, until a rejection of that host and port or a
failed send makes it eligible again, and for at most 1024 host and port pairs per binding; the acceptances of further
pairs are never reported. The backend takes a report only for a host and port the binding's grant admits, bounds the
text it carries, and files it under a subsystem of its own, `plugin:{type}:{id}:pool`, the id being the one the
binding's host services were built for. A pool therefore cannot clear an alert the backend raised itself, which uses
`plugin:{type}:{id}`, and an operator sees a certificate alert from the backend and one from the pool as two
alerts. The validation callback of a client behind a proxy does not know the destination port, so the pool reports only
for a host it uses over TLS on exactly one port; a host used over TLS on two or more ports produces no reports. The
verdict itself is not affected.

## Host patterns

Operator `Host` and `PrivateHost` entries and a plugin's fixed hosts share one grammar, `[pattern][:port]`:

- Labels are separated by dots. A label is 1 to 63 ASCII letters, digits, `-` or `_`, and does not start or end
  with `-`; an internationalised label is accepted when its punycode form follows that rule. One trailing dot is
  ignored, and case never matters.
- `*` matches exactly one label and `**` one or more. A wildcard is a whole label, only the first one, and is
  followed by at least one other label (`*.example.com`, `**.example.com`).
- `:port` is 1 to 65535 in digits, or `:*`; an omitted port means any port.
- An IPv6 address is written in brackets, `[fd00::20]` or `[fd00::20]:8443`, without a zone index. An IPv4
  address is written as it is, since its labels are digits. Either then matches a URL that names that address.
- A scheme (`https://`), a path, a query, user information, a space or an unbracketed IPv6 address is refused.
- An internationalised name may be written in Unicode or in punycode: both are kept in punycode and match a host
  given in either form, at URL time and at connect time.

A `Host` entry naming an address is what lets a URL with that address through a strict list. An `IpAddress` entry
does not; it only opens the connect-time private-address block.

## Clients that do not use the guard

The camera proxy client and the media-plane control, WHEP and remux clients are built **without** the guard. The guard
blocks RFC 1918 addresses at connect, and a Kubernetes ClusterIP is one; these clients exist to reach a plugin's
workload or the media plane's workload, both on the provider's own network. The camera proxy's origin is named by the
owning plugin; the media plane's address is derived from the workload Reeve deployed for it. Each client disables
redirects, so the request goes only to the origin as named, and each has a bounded connect timeout. A plugin that
controls its camera origin can reach internal addresses this way, so [choose with care who may install a camera
plugin](known-limitations.md#camera-and-media-clients-reach-internal-addresses).

Some clients reach an address only an administrator sets and are not guarded, because that address is usually
on the LAN or in the cluster: the S3 object-storage endpoint (from configuration or the storage administration
page), a Vault or OpenBao address (from configuration), and the external gateway URL the workload gateway's upgrade
probe dials. The GitHub repository client reaches GitHub's hosts only, through a host allowlist rather than the
address check. A C# script block that sets `GuardEgress = false` on its client opts out of the guard on purpose. A script that runs in
the pool of the plugin `csharp-script` gets a client of that plugin's egress, where `GuardEgress` has no effect and the
egress proxy guards every request.

## Addresses supplied by other callers

- **Blueprint repositories.** Repository URLs and the raw-URL template are SSRF-validated when they are
  added, so a hostile template host, such as a link-local metadata address, cannot be persisted. Every
  sync request and every redirect hop must stay on `Repositories:AllowedHosts`, and a refused one is
  written to the block log. The repository token is attached through the one repository token decision
  (`RepositoryAuthorization`) that every repository type, index and registry client uses: only over https,
  and only where the repository's own host allows it: GitHub's API, raw and archive hosts for a repository on a
  GitHub host, a GitLab repository's own host and project path, and the repository's own host and port for a
  repository on any other host. The blueprint client does not follow redirects
  itself: the same decision runs again at each hop, which drops the token outside that scope. The widget,
  GitLab plugin and index clients behave the same way; the GitHub plugin client and the OCI client let the runtime
  follow redirects, which removes the `Authorization` header on every hop. A GitLab repository URL that names no project
  path cannot be given a credential. A
  self-hosted GitLab is inferred from the hostname and read through the REST raw-file endpoint with
  `PRIVATE-TOKEN` and `%2F`-encoded paths, because the web raw route redirects token requests to the
  sign-in page.
- **Device onboarding.** A device's network location is validated before the provider is touched. It must
  be an IP literal that round-trips to its canonical form (no hostnames, URLs, `ip:port` or lax numeric
  forms) in RFC 1918, link-local or IPv6 unique-local space; an IPv4-mapped address is unwrapped and
  re-checked; public, loopback, unspecified, multicast and carrier-grade-NAT addresses are refused. A
  narrowing check also refuses link-local and scope-id addresses, because the commissioner runs in another
  network namespace where they name no interface; that refusal is terminal and names setup-code pairing as
  what works.

## The blocked-egress log

Every refusal is recorded: host, port, reason, subsystem, resolved address, and the attributed plugin type, plugin
instance (only where the subject is one) or workflow execution. A visible block log turns "the integration silently does
nothing" into a diagnosable event.

Recording never blocks the request: observations go through a bounded channel that drops the oldest entry under
sustained overflow. The writer coalesces identical signals: each replica keeps one row an hour for a subject, host, port,
reason and user, however many workflow executions are refused, and counts the repeats in it. The row shows the scheme and
the resolved address of the first refusal and the workflow execution of the latest one. It also caps the rows per host in
a flush window, so a noisy host cannot flood the table. An over-long text field is truncated to its column, and an
unparsed URL gets a stand-in host, so the attempt still has a row. Drops and cap sheds are logged as deltas per flush.

Each flush also raises an `egress.denied` alert for every subject, host and port refused in it, and the same
subject's next allowed call to that host and port clears it (see [alerts](../../reference/alerts.md)). The
clear is queued and never runs in the request, and a denial recorded after the allowed call stays open.

Rows are paginated, filterable, exportable and pruned after a retention window. The CSV export streams only
after the `egress.view` check passes. One-click unblock adds the host to the allowlist; unblocking a private
address requires an explicit confirmation, because it is the usual pivot of a server-side request forgery.

Not every refusal can be unblocked that way. A refusal attributed to a *plugin's* host allowlist is
fixed by granting that host to that plugin, not by an operator allowlist entry. Scheme,
embedded-credential and DNS refusals cannot be fixed by allowlisting at all.

## Successful calls are logged too

Outbound calls from vended plugin clients and from workflow script blocks record the URL, sanitised with
secrets and authorization headers stripped, and the response status, visible in the plugin call log and the
workflow execution log. A pooled plugin's calls are not in the plugin call log: its pool process writes them to the
binding's log, the log of the instance or the scope (see [what the log holds](#what-the-log-holds)).

## TLS trust for a private CA

`Tls__TrustedCaCertificates` adds CA roots to the host's own outbound TLS, after the system roots: a
certificate the system roots accept is accepted, a host name mismatch or a missing certificate is never
rescued, and with no list nothing changes. The list is read once at start. Every `IHttpClientFactory`
client gets this trust after its own configuration, and only when its primary handler sets no validation
callback or chain policy of its own.

It is trusted by the guarded clients above (including a plugin's HTTP egress and its OAuth token exchange, and
the OIDC back-channel), the other `IHttpClientFactory` clients (GitHub, camera and media plane), the OTLP trace
and metric exporters, the S3 object-storage client, Vault and OpenBao (together with the provider's own
`CaBundle`), the gateway upgrade probe, and MQTT connections that set no `CaFilePath`, including a
plugin's. A plugin that opens its own TLS can ask for `IHostTlsTrust`.

It does not cover:

- Npgsql, which keeps the trust settings of its connection string, and the Kubernetes and
  Docker clients, which trust the cluster CA or a socket.
- The Serilog Grafana Loki sink, built from configuration outside the host's dependency injection.
- An OTLP exporter configured with its own mTLS options (`OTEL_EXPORTER_OTLP_CERTIFICATE`, client
  certificate): it validates against that CA and bypasses the list.
- A pinned plugin host, an MQTT `CaFilePath`, and any client that sets its own validation: each is an
  explicit narrowing that the list does not widen. A `CaFilePath` replaces the system roots with that one CA;
  intermediates the broker presents complete the chain to it but never become an anchor, and the broker
  certificate must still name the broker's host and carry the server-authentication usage.
- Plugin code that builds its own client without `IHostTlsTrust`, and workloads, which receive the list as
  an environment value instead.

The listed-CA check does no revocation check. On MQTT that differs from the platform verdict: a revoked
broker certificate issued by a listed CA is accepted.

### Certificate pinning

Pinning is per host: an exact allowlist of leaf SHA-256 thumbprints, where chain and name errors are
ignored (the point of pinning a self-signed LAN device) and every other certificate is refused. Unpinned
hosts keep normal validation. A pinned host completes its handshake inside the connect callback and returns
the negotiated stream, the one place the handshake can be controlled, so it never reaches the host trust
list. 
### No TLS session resumption

The `Reeve.Api` process and the pool process (`Reeve.PluginHost`) never resume a TLS session: each runs with
`System.Net.Security.DisableTlsResume`,
and the clients the host builds also turn resumption off in their own options
([constraint](../constraints.md#outbound-tls-clients-do-not-resume-sessions)). A resumed session is
validated against the leaf cached in the session, not the one the server currently serves, and the
process-wide ticket cache passes it on, so a server that reloads a short-lived leaf at each renewal (such as
OpenBao) would be refused with `NotTimeValid` once the cached leaf expired. The runtime switch also covers
.NET plugins that open their own TLS, an MQTT client among them, and library clients. Each new connection costs a full handshake,
and inbound resumption in Kestrel is lost too, which matters little behind an ingress. A plugin workload
container or a test host is a different process and is not covered.

### Key exchange

Reeve sets no TLS group or cipher list. Every .NET client and listener, Npgsql included, uses the defaults of
the OpenSSL in the image, and on the backend image's OpenSSL 3.5 those offer X25519MLKEM768 (X25519 combined with
ML-KEM-768, RFC 10024) first and then X25519 and the NIST curves. A TLS 1.3 server that supports the hybrid agrees on it,
so the traffic resists a future quantum computer; one that does not falls back to X25519. The pool process inherits the
same, and the Matter bridge does the same through Node's bundled OpenSSL. `OPENSSL_CONF` pointing at a file whose
`system_default` section sets `Groups` changes the list for the whole process; there is no Reeve setting for it. A host
run outside the published images on an OpenSSL older than 3.5 offers only classical groups.

### Certificate rejection alerts

A rejected server certificate raises `tls.certificate_rejected`. The report never blocks or alters the
verdict. The rejection text names only the chain status left after the operator's roots were tried, so a private
CA's `PartialChain` does not appear. Log lines are throttled to one per subsystem and host per interval,
while the alert is raised on every rejection; a container without an alert store only logs.

The alert is cleared by the next accepted handshake of the same subsystem to the same host, whatever issuer
the accepted certificate names, and on every replica. The usual cause is a replaced certificate (a renewed
leaf, a new intermediate), after which the old rejection describes nothing that still happens. A plugin instance is its own subsystem, so one instance's success never clears
another's rejection. A pooled plugin's reports have a subsystem of their own, described under
[TLS in the pool](#tls-in-the-pool).

## Containing a plugin's own connections

**Put a Kubernetes network policy or an egress firewall around the pools to limit the connections a plugin opens
itself.** The guard and the block log cover the client Reeve gives a plugin. A plugin that constructs its own HTTP
client bypasses both entirely: such a call is neither blocked nor recorded. A plugin in a pool is no exception, .NET or
native, because its own sockets do not pass the proxy and no address or port is closed to them. Reeve leaves this to
the network layer, where every connection can be seen; intercepting only some of them in the application would create
false confidence. See [plugin trust](plugin-trust.md) and [the
constraint](../constraints.md#only-the-vended-http-client-is-gated).

## Rules for contributors

- **Register every new outbound HTTP client with the shared guarded handler.** A bare client registration silently opts
  out of every egress control and out of the block log. A client that must reach in-cluster addresses, as the camera
  and media-plane clients do, disables redirects and is listed in [security
  boundaries](known-limitations.md#camera-and-media-clients-reach-internal-addresses).
- Do not add a redirect-following handler of your own; use the safe wrapper.
- Do not relax the connect-time check to make a test pass. Point the test at a documentation-range
  address or use the allowlist the same way an operator would.

## Failure modes

| Symptom | Cause |
|---|---|
| An integration silently reaches nothing | A private or loopback target refused at connect time. Read the blocked-egress log. |
| A plugin cannot reach a service on the Reeve host's loopback | Loopback is always closed to plugins. Only an exact `IpAddress` entry of the allowlist opens it. |
| A plugin's HTTP calls bypass the deployment's HTTP proxy | The vended client never uses the system proxy, so the address check sees the real target. A pooled plugin's client uses the backend's own proxy and nothing else. |
| A pooled plugin's request fails with an `HttpRequestException` | The proxy refused the connection or could not dial it, and the inner exception is the HTTP client's SOCKS failure. A closed address leaves a blocked-egress row, and so does a lookup that answers no address (`DnsUnresolvable`); a name the DNS lookup fails for (`HostNotFound`) and a refused connection leave none. A target that does not answer within the connect timeout is an `OperationCanceledException` whose inner exception is a `TimeoutException`, not an `HttpRequestException`: the client's own connect timeout is the same value as the proxy's dial bound and starts first. When the client gave up first, the proxy's dial may still complete, and the backend then logs a closed connection with 0 bytes and clears an open `egress.denied` alert for that host and port. The backend not answering the admission question fails the request the same way. A host outside the grant throws `PluginEgressNotAllowedException` instead. |
| A plugin's OAuth step fails with `oauth_token_endpoint_not_granted` | The token endpoint's host is not among the hosts the plugin requests. The plugin has to request it. |
| OIDC sign-in fails against an identity provider on the LAN | The back-channel refuses private addresses unless `Authentication:Oidc:AllowPrivateMetadata` is on or the provider's host is on the private-host list. Read the blocked-egress log for `core:oidc`. |
| A plugin cannot reach a LAN service under a fixed manifest name | `Plugins:Egress:LanOnlyThroughOwnerAddresses` is on. The address has to come from the owner, or the host has to be on the operator's private-host list. |
| One-click unblock refuses | The refusal was attributed to a plugin's host allowlist, or it was a scheme, credential or DNS refusal, none of which an operator allowlist can fix. |
| An allowlist entry with a port does not narrow anything | Private-host entries match host only; the port is ignored. |
| A redirect chain fails partway | The allowlist is re-checked at every hop; a later hop was not granted. |
| A secret provider or broker fails with `NotTimeValid` after its certificate was renewed | A client outside the `Reeve.Api` process resumed a TLS session against the old leaf. |
| `tls.certificate_rejected` for a private-CA host | The CA is not in `Tls__TrustedCaCertificates`, or the client sets its own validation and the list does not apply. |
