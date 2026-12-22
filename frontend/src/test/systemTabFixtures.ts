export const INSTANCE_A = '11111111-1111-4111-8111-111111111111'
export const WORKLOAD_A = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'

export function wireVolume(overrides: Record<string, unknown> = {}) {
  return {
    volumeId: 'data', mountPath: '/data', requestedSize: '10Gi', actualCapacity: '10Gi', storageClassName: 'fast',
    resizeState: 'stable', resizeMessage: null, ...overrides,
  }
}

export function wireWorkload(overrides: Record<string, unknown> = {}) {
  return { id: WORKLOAD_A, state: 'Running', needsAttention: false, pluginInstanceId: INSTANCE_A, workloadId: 'bridge', displayName: 'Matter hub', ...overrides }
}

export function workloadsDetail(overrides: Record<string, unknown> = {}) {
  return {
    workloads: [wireWorkload()],
    volumes: [{ workloadInstanceId: WORKLOAD_A, providerAvailable: true, volumes: [wireVolume()], message: null }],
    volumesAwaitingDecision: 0,
    ...overrides,
  }
}

export function gatewayDetail(overrides: Record<string, unknown> = {}) {
  return {
    liveSessions: [], liveSessionCount: 0, recentHandshakeFailures: [], lastSeenConnectedFromDiagnostics: 0,
    totalInstancesWithDiagnostics: 0,
    workloads: [{ workloadInstanceId: WORKLOAD_A, pluginInstanceId: INSTANCE_A, workloadId: 'bridge', displayName: 'Matter hub' }], ...overrides,
  }
}

export function wireCertificate(overrides: Record<string, unknown> = {}) {
  return {
    source: 'Tls:TrustedCaCertificates', subject: 'CN=Home CA', issuer: 'CN=Home CA', thumbprint: 'AA11',
    notBeforeUtc: '2025-01-01T00:00:00Z', notAfterUtc: '2030-01-01T00:00:00Z', valid: true, expired: false,
    expiresWithin30Days: false, ...overrides,
  }
}
