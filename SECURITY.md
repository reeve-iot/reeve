# Security policy

## Reporting a vulnerability

Report privately through GitHub private vulnerability reporting on the
[`reeve-iot/reeve`](https://github.com/reeve-iot/reeve) repository: use **Report a vulnerability** on the
repository's **Security** tab, or open
[a new advisory](https://github.com/reeve-iot/reeve/security/advisories/new). This is the only reporting channel. Do not open a
public issue, pull request or discussion.

Include the affected version, the configuration that reproduces the problem, the steps to reproduce it,
the observed behaviour and the expected behaviour, and what an attacker gains.

The report stays visible only to you and the maintainers. We answer and discuss the fix in the advisory, and publish
it once a fixed release is out, crediting you unless you ask not to be. Please do not publish details before that.

## Supported versions

| Version | Supported |
|---|---|
| 1.0.x | Yes |

Security fixes go into the newest 1.0.x release. Upgrade to it before reporting a problem you found on an older build.

## Scope

| In scope | Out of scope |
|---|---|
| Authentication and authorization flaws | Vulnerabilities in third-party dependencies (report those upstream) |
| Broken access control, including cross-user data access | Missing hardening on a development profile |
| Injection of any kind | Social engineering and physical access |
| Data exposure at rest or in transit | Anything requiring an already-compromised host or database |
| Cryptographic weakness | Behaviour documented below as an accepted limitation |
| Server-side request forgery and egress bypass | Denial of service by ordinary resource exhaustion |

There is no bug bounty programme.

## The security model in one page

Reeve is designed for a household or small organisation running its own instance. The model assumes a trusted
operator with server access. It defends the users of an instance from each other and the instance from the internet.

**Sessions.** Web and mobile sign-in produces a server-side session record behind an opaque
`HttpOnly` cookie. No session credential or access token is kept where page script can read it, so a
cross-site scripting bug has no sign-in to exfiltrate; the one token held in browser storage is a
five-minute, single-purpose step-up proof kept across an identity-provider round trip. Every request
reads the session record, so revoking a session takes effect on the next request. A reload
re-authenticates from the cookie.

**Authorization.** Every privileged operation is gated by a string permission code. Most check it inside
the service that performs the operation, so a second caller cannot reach the operation ungated; the rest
are gated by the controller that exposes them. Device access follows one rule: the detail read and the
command path call the same evaluator, and the list query applies a SQL translation of it.

**Credentials.** Passwords are hashed with a versioned, iterated KDF; backup codes with Argon2id at
interactive parameters. TOTP and WebAuthn are second factors and step-up proofs, never the sole way
into an account. Disabling a second factor, adding or revoking a credential, regenerating backup codes,
setting a first password and revealing a stored secret each consume a step-up token bound to that one
purpose.

**Machine access.** Personal access tokens are stored only as a hash, beside a short display prefix. A token's effective permissions
are the intersection of a fixed capability ceiling, the token's own scope and its owner's current
permissions, so a token can never outlive or outrank the person who issued it. Interactive-only
surfaces refuse bearer tokens outright.

**Egress.** Outbound HTTP from core features (webhooks, workflow requests and scripts, repository and
index fetches, the OIDC back-channel) goes through a guard that refuses private, loopback, link-local,
cloud-metadata, carrier-grade NAT and multicast addresses unless the operator allowlists them; a host entry
never opens a link-local or metadata address, only an exact address entry does. Plugin egress (the vended
HTTP client and the OAuth token exchange the host performs for a plugin)
reaches only the hosts the plugin's grant admits. For those hosts, LAN addresses (RFC 1918 and unique-local)
are open by default, so a plugin can reach devices on the household network; loopback, link-local, cloud
metadata, carrier-grade NAT and multicast stay closed with no switch. The installation setting
`Plugins:Egress:LanOnlyThroughOwnerAddresses` limits plugins to LAN addresses the owner named. Both
checks run at connect time, after DNS resolution, rather than at URL-parse time. Refusals are recorded,
coalesced under load, with the host, the reason and the plugin or workflow where one applies. A few
first-party clients do not use the connect-time guard: the camera and media-plane proxies, object storage,
secret providers and the workload gateway probe.

**Secrets at rest.** Second-factor secrets, integration settings, repository credentials, plugin OAuth
tokens, per-plugin blobs and object-storage payloads are encrypted with ASP.NET Data Protection under
per-feature purposes (per plugin instance for plugin blobs), over a key ring stored in the database and
shared by all replicas. The key ring is wrapped by an external key-encryption key only when one is
configured. An identity provider's refresh token is held unencrypted in the Redis session record.

**Audit.** Privileged mutations write structured audit rows. Role and permission changes made through
the administration API, issuing and revoking personal access tokens, and adding or removing a second
factor write theirs in the same transaction as the change; other audit writes are a separate
best-effort save after the change.

Detail lives in [docs/architecture/security/](docs/architecture/security/): [authentication](docs/architecture/security/authentication.md),
[authorization](docs/architecture/security/authorization.md),
[plugin trust](docs/architecture/security/plugin-trust.md),
[network egress](docs/architecture/security/network-egress.md),
[secrets and audit](docs/architecture/security/secrets-and-audit.md) and
[known limitations](docs/architecture/security/known-limitations.md).

## Accepted limitations

These are deliberate design positions, not defects. Understanding them is part of operating Reeve
safely.

**A native plugin is trusted code.** A native plugin is a .NET assembly loaded into the backend
process. Its declared permissions, device-type scope and host allowlist are **consent and an audit
trail, not containment**: in-process code can reach the process's database connection, cache and
data-protection key ring by ordinary reflection, and can bypass the egress guard by constructing its
own HTTP client. The isolated load context exists for hot-reload, not isolation. Install a native
plugin only from a publisher you would trust to run any other program on your server. The WASM lane
exists so plugins can be written in languages other than C#, and it is also a real sandbox: a module
reaches the host only through host functions, each of which refuses unless its capability was granted.
Every module the host loads, whether to read its `describe` at install, to run a workflow block or for a
plugin instance, runs with its memory capped at 32 MiB and each call stopped once it has run 30 seconds and
control is back in guest code.

**Workflow C# scripting is unsandboxed on purpose.** The scripting block compiles and executes
arbitrary C# in-process with full host privileges. Reflection defeats any in-process allowlist, so a
sandbox would be theatre; access control is the control instead. Treat the scripting permission as
equivalent to deploy access on the host, grant it to administrators only, and never evaluate
untrusted input, such as a webhook body or a device payload, inside a script block.

**A privileged workload's image digest is not a consent axis.** Whether a plugin update escalates
privilege is decided server-side by comparing the consented profile against the profile derived from
the new release and the submitted parameters. The container image digest is deliberately excluded, so
a new build of an already-consented privileged workload applies without a fresh acknowledgement. The
change is visible afterwards in the informational note and the audit trail, but nothing withholds it.

**The audit log is detection, not prevention.** Audit rows carry no append-only constraint and no
hash chain. Write access to the database can rewrite history undetectably. Treat the audit trail as
evidence for an operator, not as tamper-proof.

**Egress control ends at the process boundary.** The guard and the block log cover the guarded framework
clients, the vended plugin client and the workflow script client. A native plugin that constructs a raw HTTP
client is neither blocked nor recorded. Containing that is an infrastructure concern, such as a network
policy or an egress firewall, and is deliberately not attempted in the application layer.

**Bootstrap values must be strong.** The backend checks the signing keys for presence and a minimum length of 32
characters, and the initial administrator password for presence only. It has no weak-value blocklist, so choose strong
values. The Helm chart additionally refuses known placeholder strings in an inline `secrets.jwtSigningKey.value`,
`secrets.bootstrapAdminPassword.value` and `database.password.value` at render time. The initial administrator must change the password at the first
sign-in.

**Backup is delegated to infrastructure.** There is no in-application backup action. Use the
Postgres-native tooling described in [backup and restore](docs/operations/backup-and-restore.md).

## Operator rules

- Generate the signing keys and the initial administrator password before first start. `deploy/scripts/bootstrap-secrets.sh` generates random ones for Docker Compose.
- Terminate TLS in front of the application and set HSTS at that edge. The application emits its own
  security response headers, but only the TLS terminator can speak for the whole origin.
- Grant the workflow scripting permission to administrators only.
- Prefer a WASM plugin for community code where one exists; treat a native plugin install as a
  code-deployment decision. The WASM lane is experimental: its sandbox is unproven in production use, and a
  release may change or remove the lane.
- Review the blocked-egress log when an integration appears to do nothing.
- Keep plugin workloads away from Redis: it holds the session store, and whoever can read or write it can take or
  mint a signed-in session. The Compose stack and the Helm chart's built-in Redis require a password by default
  (Compose reads `secrets/redis-password`; the chart generates one into `<fullname>-redis` unless
  `redis.builtin.passwordSource` names one, and refuses under `argocd.enabled` until it does). On Kubernetes the chart creates no network
  policy, so add one of your own that admits only the backend pods (an example is in
  [deployment](docs/operations/deployment.md#network-policy)), and give an external Redis a password of its own.
- Redis also carries the requests replicas send each other. Each one is authenticated with
  `Cluster:Redis:AskAuthenticationKey`, a key every replica shares and a host refuses to start without (Compose reads
  `secrets/cluster-ask-key`; the chart generates `<fullname>-cluster-ask` unless `cluster.ask.keySource` names one),
  so a writer of Redis cannot make a replica run a handler or forge an answer. Whoever holds the key counts as a
  replica: keep it with the other backend secrets, and rotate it as described in
  [configuration](docs/operations/configuration.md#authenticating-requests-between-replicas).

## Code of conduct

Participation is governed by the [Contributor Covenant](CODE_OF_CONDUCT.md).
