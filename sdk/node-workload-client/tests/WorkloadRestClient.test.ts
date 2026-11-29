import { describe, it, expect, vi } from 'vitest';
import {
  WorkloadRestClient,
  WorkloadRestEnvVars,
  WorkloadRestError,
  WorkloadNotConsentedError,
  WorkloadUnauthorizedError,
  type FetchLike,
  type FetchLikeResponse,
  type WorkloadSelfConfig,
} from '../src/session/rest.js';

const TOKEN = 'rwt_super_secret_token_value_that_must_never_be_logged';

const SELF: WorkloadSelfConfig = {
  instanceId: '11111111-1111-1111-1111-111111111111',
  moduleId: 'acme.zwave',
  workloadId: 'controller',
  specHash: 'sha256:abc',
  appVersion: '1.2.3',
  gatewayUrl: 'ws://gw',
  backendBaseUrl: 'https://reeve.example.com',
  parameters: { logLevel: 'debug', apiKey: '***' },
  siblingWorkloadHosts: { paired: 'acme-zwave-paired-0a1b2c3d' },
};

function clientFor(body: unknown): WorkloadRestClient {
  return new WorkloadRestClient({
    backendBaseUrl: 'https://reeve.example.com',
    token: TOKEN,
    fetch: async () => jsonResponse(200, body),
  });
}

function jsonResponse(status: number, body: unknown): FetchLikeResponse {
  return {
    ok: status >= 200 && status < 300,
    status,
    json: async () => body,
    text: async () => JSON.stringify(body),
  };
}

describe('WorkloadRestClient.getSelf (sidecar→backend REST)', () => {
  it('GETs {backendBaseUrl}/api/workloads/self with a bearer header and parses the typed projection', async () => {
    const calls: Array<{ url: string; init: Parameters<FetchLike>[1] }> = [];
    const fetchStub: FetchLike = async (url, init) => {
      calls.push({ url, init });
      return jsonResponse(200, SELF);
    };

    const client = new WorkloadRestClient({
      backendBaseUrl: 'https://reeve.example.com',
      token: TOKEN,
      fetch: fetchStub,
    });

    const result = await client.getSelf();

    expect(calls).toHaveLength(1);
    expect(calls[0]!.url).toBe('https://reeve.example.com/api/workloads/self');
    expect(calls[0]!.init.method).toBe('GET');
    expect(calls[0]!.init.headers.Authorization).toBe(`Bearer ${TOKEN}`);
    expect(result.instanceId).toBe(SELF.instanceId);
    expect(result.moduleId).toBe('acme.zwave');
    expect(result.parameters.logLevel).toBe('debug');
    expect(result.parameters.apiKey).toBe('***');
    expect(result.siblingWorkloadHosts.paired).toBe('acme-zwave-paired-0a1b2c3d');
  });

  it('tolerates trailing slashes on backendBaseUrl (no doubled path)', async () => {
    let seenUrl = '';
    const client = new WorkloadRestClient({
      backendBaseUrl: 'https://reeve.example.com///',
      token: TOKEN,
      fetch: async (url) => {
        seenUrl = url;
        return jsonResponse(200, SELF);
      },
    });

    await client.getSelf();

    expect(seenUrl).toBe('https://reeve.example.com/api/workloads/self');
  });

  it('surfaces a 403 as a typed WorkloadNotConsentedError', async () => {
    const client = new WorkloadRestClient({
      backendBaseUrl: 'https://reeve.example.com',
      token: TOKEN,
      fetch: async () => jsonResponse(403, { title: 'not consented' }),
    });

    const error = await client.getSelf().then(
      () => null,
      (e: unknown) => e,
    );

    expect(error).toBeInstanceOf(WorkloadNotConsentedError);
    expect((error as WorkloadNotConsentedError).status).toBe(403);
  });

  it('surfaces a 401 as a typed WorkloadUnauthorizedError', async () => {
    const client = new WorkloadRestClient({
      backendBaseUrl: 'https://reeve.example.com',
      token: TOKEN,
      fetch: async () => jsonResponse(401, { title: 'unauthorized' }),
    });

    const error = await client.getSelf().then(
      () => null,
      (e: unknown) => e,
    );

    expect(error).toBeInstanceOf(WorkloadUnauthorizedError);
    expect((error as WorkloadUnauthorizedError).status).toBe(401);
  });

  it('surfaces any other non-2xx as a WorkloadRestError carrying the status', async () => {
    const client = new WorkloadRestClient({
      backendBaseUrl: 'https://reeve.example.com',
      token: TOKEN,
      fetch: async () => jsonResponse(500, { title: 'boom' }),
    });

    const error = await client.getSelf().then(
      () => null,
      (e: unknown) => e,
    );

    expect(error).toBeInstanceOf(WorkloadRestError);
    expect((error as WorkloadRestError).status).toBe(500);
    expect(error).not.toBeInstanceOf(WorkloadNotConsentedError);
  });

  it('never logs the token and never puts it in the URL or error surface', async () => {
    const consoleSpies = [
      vi.spyOn(console, 'log').mockImplementation(() => {}),
      vi.spyOn(console, 'info').mockImplementation(() => {}),
      vi.spyOn(console, 'warn').mockImplementation(() => {}),
      vi.spyOn(console, 'error').mockImplementation(() => {}),
      vi.spyOn(console, 'debug').mockImplementation(() => {}),
    ];
    try {
      let seenUrl = '';
      const client = new WorkloadRestClient({
        backendBaseUrl: 'https://reeve.example.com',
        token: TOKEN,
        fetch: async (url) => {
          seenUrl = url;
          throw new Error('network down');
        },
      });

      const error = await client.getSelf().then(
        () => null,
        (e: unknown) => e,
      );

      expect(error).toBeInstanceOf(WorkloadRestError);
      expect((error as Error).message).not.toContain(TOKEN);
      expect(seenUrl).not.toContain(TOKEN);
      for (const spy of consoleSpies) {
        for (const call of spy.mock.calls) {
          expect(JSON.stringify(call)).not.toContain(TOKEN);
        }
      }
    } finally {
      consoleSpies.forEach((s) => s.mockRestore());
    }
  });
});

describe('WorkloadRestClient.fromEnvironment (reads backendBaseUrl from REEVE_BACKEND_URL)', () => {
  it('builds a client from REEVE_BACKEND_URL + REEVE_WORKLOAD_TOKEN and dials the resolved base', async () => {
    let seenUrl = '';
    let seenAuth = '';
    const fetchStub: FetchLike = async (url, init) => {
      seenUrl = url;
      seenAuth = init.headers.Authorization;
      return jsonResponse(200, SELF);
    };

    const client = WorkloadRestClient.fromEnvironment(
      {
        [WorkloadRestEnvVars.BackendBaseUrl]: 'https://backend.internal',
        [WorkloadRestEnvVars.WorkloadToken]: TOKEN,
      },
      fetchStub,
    );

    await client.getSelf();

    expect(seenUrl).toBe('https://backend.internal/api/workloads/self');
    expect(seenAuth).toBe(`Bearer ${TOKEN}`);
  });

  it('throws naming REEVE_BACKEND_URL when the backend base is absent', () => {
    expect(() =>
      WorkloadRestClient.fromEnvironment({ [WorkloadRestEnvVars.WorkloadToken]: TOKEN }),
    ).toThrowError(/REEVE_BACKEND_URL/);
  });

  it('throws naming REEVE_WORKLOAD_TOKEN when the token is absent', () => {
    expect(() =>
      WorkloadRestClient.fromEnvironment({ [WorkloadRestEnvVars.BackendBaseUrl]: 'https://x' }),
    ).toThrowError(/REEVE_WORKLOAD_TOKEN/);
  });
});

describe('WorkloadRestClient.getSelf rejects a wire it does not know', () => {
  it('throws naming the field when the response lacks moduleId', async () => {
    const { moduleId: _dropped, ...withoutModuleId } = SELF;
    void _dropped;
    const stale = { ...withoutModuleId, pluginTypeId: 'acme.zwave' };

    await expect(clientFor(stale).getSelf()).rejects.toThrow(/moduleId/);
    await expect(clientFor(stale).getSelf()).rejects.toBeInstanceOf(WorkloadRestError);
  });

  it.each(['instanceId', 'workloadId', 'parameters', 'siblingWorkloadHosts'] as const)(
    'throws when the required field %s is absent',
    async (field) => {
      const body: Record<string, unknown> = { ...SELF };
      delete body[field];

      await expect(clientFor(body).getSelf()).rejects.toThrow(new RegExp(field));
    },
  );

  it('does not reject on an absent OPTIONAL field', async () => {
    const { specHash: _drop, ...withoutSpecHash } = SELF;
    void _drop;

    await expect(clientFor(withoutSpecHash).getSelf()).resolves.toMatchObject({ moduleId: 'acme.zwave' });
  });

  it('throws when the body is not a JSON object', async () => {
    await expect(clientFor(['not', 'an', 'object']).getSelf()).rejects.toThrow(/not a JSON object/);
  });
});
