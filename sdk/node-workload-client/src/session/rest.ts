/** The self-scoped sidecar→backend REST client. Reaching this surface is gated on a consented
 * `privileges.callsBackendRest`; the token is a bearer header ONLY and is never logged. */

/** Mirrors the backend `WorkloadSelfResponse` DTO field-for-field; secret parameter values arrive already
 * MASKED to the `"***"` sentinel, never plaintext. */
export interface WorkloadSelfConfig {
  /** The caller instance's identity — the token→instance binding target. */
  instanceId: string;
  /** The module this instance belongs to. */
  moduleId: string;
  /** The manifest workload id this instance materializes. */
  workloadId: string;
  /** SHA-256 of the desired (rendered) spec — the sidecar's `REEVE_SPEC_HASH`; null before first render. */
  specHash: string | null;
  /** The deploying module/app version (`REEVE_APP_VERSION`); null for an adopted pre-Workloads image. */
  appVersion: string | null;
  /** The effective session-gateway base URL the sidecar dials (`REEVE_GATEWAY_URL`); null when unset. */
  gatewayUrl: string | null;
  /** The backend's externally-reachable base URL (`bootstrap:backendBaseUrl`); null when unset. */
  backendBaseUrl: string | null;
  /** RESOLVED install-time parameters. Any value the manifest does not positively declare a non-password
   * type is already MASKED by the backend, so this fails closed. */
  parameters: Record<string, string | null>;
  /** Service-DNS host of each SIBLING workload, keyed by `workloadId`. Excludes the caller's own. */
  siblingWorkloadHosts: Record<string, string>;
}

/** A subset of WHATWG `fetch`, narrow enough that a test can inject a stub without DOM lib types. */
export type FetchLike = (
  url: string,
  init: {
    method: string;
    headers: Record<string, string>;
    signal?: AbortSignal;
  },
) => Promise<FetchLikeResponse>;

/** The subset of the `fetch` Response {@link WorkloadRestClient} consumes. */
export interface FetchLikeResponse {
  readonly ok: boolean;
  readonly status: number;
  json(): Promise<unknown>;
  text(): Promise<string>;
}

/** Options for a {@link WorkloadRestClient}. */
export interface WorkloadRestClientOptions {
  /** The backend's externally-reachable base URL. The self path is appended; a trailing slash is tolerated. */
  backendBaseUrl: string;
  /** The per-instance workload credential (`rwt_…`) — sent as a bearer header only, never logged. */
  token: string;
  /** Injected `fetch` seam. Defaults to the runtime global `fetch` (Node ≥18). */
  fetch?: FetchLike;
}

/** Base error for {@link WorkloadRestClient}. Deliberately captures the token in no field or message. */
export class WorkloadRestError extends Error {
  /** The HTTP status code, or `0` for a transport/parse fault with no response. */
  readonly status: number;

  constructor(message: string, status: number) {
    super(message);
    this.name = 'WorkloadRestError';
    this.status = status;
  }
}

/** Thrown on a 403: the flag, not the token, authorizes REST. Typed so a sidecar can tell "not consented"
 * from a transient failure and stop retrying. */
export class WorkloadNotConsentedError extends WorkloadRestError {
  constructor(message = 'The workload instance has not consented to the callsBackendRest privilege.') {
    super(message, 403);
    this.name = 'WorkloadNotConsentedError';
  }
}

/** Thrown on a 401. Typed so a sidecar can trigger a re-provision rather than treat it as a config problem. */
export class WorkloadUnauthorizedError extends WorkloadRestError {
  constructor(message = 'The workload token was rejected (missing, expired, or revoked).') {
    super(message, 401);
    this.name = 'WorkloadUnauthorizedError';
  }
}

const SELF_PATH = '/api/workloads/self';

const REQUIRED_SELF_FIELDS = [
  'instanceId',
  'moduleId',
  'workloadId',
  'parameters',
  'siblingWorkloadHosts',
] as const;

function parseSelfConfig(body: unknown, status: number): WorkloadSelfConfig {
  if (typeof body !== 'object' || body === null || Array.isArray(body)) {
    throw new WorkloadRestError('The workload self response was not a JSON object.', status);
  }

  const record = body as Record<string, unknown>;
  const missing = REQUIRED_SELF_FIELDS.filter((key) => record[key] === undefined || record[key] === null);
  if (missing.length > 0) {
    throw new WorkloadRestError(
      `The workload self response is missing required field(s): ${missing.join(', ')}. ` +
        'The host is older than this client.',
      status,
    );
  }

  return body as WorkloadSelfConfig;
}

/** Drops trailing slashes in one pass; a `/\/+$/` replace is quadratic on a long run of slashes. */
function withoutTrailingSlashes(value: string): string {
  let end = value.length;
  while (end > 0 && value.charCodeAt(end - 1) === 0x2f) end--;
  return value.slice(0, end);
}

/** The reference client for the self-scoped sidecar→backend surface. Header-only auth; token never logged. */
export class WorkloadRestClient {
  private readonly baseUrl: string;
  private readonly token: string;
  private readonly fetchImpl: FetchLike;

  constructor(options: WorkloadRestClientOptions) {
    const backendBaseUrl = options.backendBaseUrl?.trim();
    if (!backendBaseUrl) {
      throw new WorkloadRestError('backendBaseUrl is required.', 0);
    }
    if (!options.token) {
      throw new WorkloadRestError('token is required.', 0);
    }

    const resolvedFetch = options.fetch ?? (globalThis as { fetch?: FetchLike }).fetch;
    if (typeof resolvedFetch !== 'function') {
      throw new WorkloadRestError(
        'No fetch implementation available; pass options.fetch or run on Node >=18.',
        0,
      );
    }

    this.baseUrl = withoutTrailingSlashes(backendBaseUrl);
    this.token = options.token;
    this.fetchImpl = resolvedFetch;
  }

  /** Builds a client from the bootstrap environment, throwing on the first missing variable: a misconfigured
   * sidecar must fail loudly. */
  static fromEnvironment(
    env: Record<string, string | undefined> = (globalThis as { process?: { env?: Record<string, string | undefined> } })
      .process?.env ?? {},
    fetchImpl?: FetchLike,
  ): WorkloadRestClient {
    const backendBaseUrl = env[WorkloadRestEnvVars.BackendBaseUrl];
    if (!backendBaseUrl || !backendBaseUrl.trim()) {
      throw new WorkloadRestError(
        `Required workload environment variable '${WorkloadRestEnvVars.BackendBaseUrl}' is missing or blank.`,
        0,
      );
    }
    const token = env[WorkloadRestEnvVars.WorkloadToken];
    if (!token || !token.trim()) {
      throw new WorkloadRestError(
        `Required workload environment variable '${WorkloadRestEnvVars.WorkloadToken}' is missing or blank.`,
        0,
      );
    }

    const options: WorkloadRestClientOptions = { backendBaseUrl, token };
    if (fetchImpl) {
      options.fetch = fetchImpl;
    }
    return new WorkloadRestClient(options);
  }

  /** Self-scoped by construction: the backend reads the target from the token's bound instance, never from a
   * caller-supplied id. Throws a typed error on 403 and 401, {@link WorkloadRestError} otherwise. */
  async getSelf(signal?: AbortSignal): Promise<WorkloadSelfConfig> {
    const init: Parameters<FetchLike>[1] = {
      method: 'GET',
      headers: {
        Authorization: `Bearer ${this.token}`,
        Accept: 'application/json',
      },
    };
    if (signal) {
      init.signal = signal;
    }

    let response: FetchLikeResponse;
    try {
      response = await this.fetchImpl(this.baseUrl + SELF_PATH, init);
    } catch {
      throw new WorkloadRestError('The workload self request failed before a response was received.', 0);
    }

    if (response.ok) {
      let body: unknown;
      try {
        body = await response.json();
      } catch {
        throw new WorkloadRestError('The workload self response was not valid JSON.', response.status);
      }
      return parseSelfConfig(body, response.status);
    }

    if (response.status === 403) {
      throw new WorkloadNotConsentedError();
    }
    if (response.status === 401) {
      throw new WorkloadUnauthorizedError();
    }

    throw new WorkloadRestError(
      `The workload self request failed with HTTP ${response.status}.`,
      response.status,
    );
  }
}

/** The bootstrap env-var names this client reads, mirroring .NET's `WorkloadSessionOptions.EnvVars`. */
export const WorkloadRestEnvVars = {
  /** `bootstrap:backendBaseUrl` → the backend's externally-reachable base URL. */
  BackendBaseUrl: 'REEVE_BACKEND_URL',
  /** The per-instance workload credential (`rwt_…`). */
  WorkloadToken: 'REEVE_WORKLOAD_TOKEN',
} as const;
