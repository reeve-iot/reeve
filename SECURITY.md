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
| The newest release | Yes |
| Older releases | Update to the newest release |

Security fixes go into the newest release. Update to it before you report a problem that you found on an older one.

## Scope

| In scope | Out of scope |
|---|---|
| Authentication and authorization flaws | Vulnerabilities in third-party dependencies (report those upstream) |
| Broken access control, including cross-user data access | Missing hardening on a development profile |
| Injection of any kind | Social engineering and physical access |
| Data exposure at rest or in transit | Anything requiring an already-compromised host or database |
| Cryptographic weakness | Behaviour documented under [design decisions to know](#design-decisions-to-know) or in [security boundaries](docs/architecture/security/known-limitations.md) |
| Server-side request forgery and egress bypass | Denial of service by ordinary resource exhaustion |

Reeve pays no bounty for a report; the credit in the advisory is yours if you want it.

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
configured. An identity provider's refresh token is encrypted the same way in the session row.

**Audit.** Privileged mutations write structured audit rows. Role and permission changes made through
the administration API, issuing and revoking personal access tokens, and adding or removing a second
factor write theirs in the same transaction as the change; other audit writes are a separate
best-effort save after the change.

Detail lives in [docs/architecture/security/](docs/architecture/security/):
[authentication](docs/architecture/security/authentication.md),
[authorization](docs/architecture/security/authorization.md), [plugin
trust](docs/architecture/security/plugin-trust.md), [network egress](docs/architecture/security/network-egress.md),
[secrets and audit](docs/architecture/security/secrets-and-audit.md) and [security
boundaries](docs/architecture/security/known-limitations.md).

## Design decisions to know

Know these to operate Reeve safely.

**A plugin is trusted code.** A plugin runs in a pool, a container apart from the backend: a .NET plugin inside the
pool's process, a native plugin as a process of its own. Its declared permissions, device-type scope and host allowlist
are **consent and an audit trail, not containment**: a .NET plugin can reach the pool's token and every other plugin of
its pool by ordinary reflection, and any plugin can bypass the egress guard by constructing its own HTTP client. The
load context of a .NET plugin exists for reload, not isolation, and the process of a native plugin limits accidents, not
its network. Install a plugin only from a publisher you would trust to run any other program on your server.

**The permission is the control for workflow C# scripting.** The scripting block compiles and runs arbitrary C# in its
plugin's pool, with the pool's privileges and the access of the workflow's owner, and without a sandbox, because
reflection defeats any in-process allowlist. Treat the scripting permission as equivalent to deploy access on the host,
grant it to administrators only, and never evaluate untrusted input, such as a webhook body or a device payload, inside
a script block.

**Consent to a privileged workload covers its profile and not its image digest.** Whether a plugin update escalates
privilege is decided server-side by comparing the consented profile against the profile derived from the new release
and the submitted parameters. The container image digest is not part of the comparison, so a new build of an
already-consented privileged workload applies without a fresh acknowledgement. The change is visible afterwards in the
informational note and the audit trail, but nothing withholds it. Approve such a workload only from a publisher you
trust with later releases too.

**The audit log is evidence for an operator.** Keep write access to the database to the backend and the people who run
it: audit rows carry no append-only constraint and no hash chain, so that access can rewrite history undetectably. Do
not treat the trail as tamper-proof.

**A network policy completes the egress control.** The guard and the block log cover the guarded framework clients, the
vended plugin client and the workflow script client. A plugin that constructs a raw HTTP client is neither blocked nor
recorded; contain that in your infrastructure, with a network policy or an egress firewall.

**Bootstrap values must be strong.** The backend checks the signing keys for presence and a minimum length of 32
characters, and the initial administrator password for presence only. It has no weak-value blocklist, so choose strong
values. The Helm chart additionally refuses known placeholder strings in an inline `secrets.jwtSigningKey.value`,
`secrets.bootstrapAdminPassword.value` and `database.password.value` at render time. The initial administrator must change the password at the first
sign-in.

## Operator rules

- Generate the signing keys and the initial administrator password before first start. `deploy/scripts/bootstrap-secrets.sh` generates random ones for Docker Compose.
- Terminate TLS in front of the application and set HSTS at that edge. The application emits its own
  security response headers, but only the TLS terminator can speak for the whole origin.
- Grant the workflow scripting permission to administrators only.
- Treat a plugin install as a code-deployment decision: install plugins only from publishers you would trust to run
  any other program on your server.
- Review the blocked-egress log when an integration appears to do nothing.
- Keep plugin workloads away from the database: it holds everything, sign-in sessions included, and only the backend
  needs its password. On Kubernetes the chart creates no network policy, so add one of your own (examples are in
  [deployment](docs/operations/deployment.md#network-policy)).

## Code of conduct

Participation is governed by the [Contributor Covenant](CODE_OF_CONDUCT.md).
