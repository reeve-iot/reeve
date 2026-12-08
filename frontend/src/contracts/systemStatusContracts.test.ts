import { describe, expect, it } from 'vitest'
import { systemStatusBoxSchema, systemStatusResponseSchema } from './systemStatusContracts'
import { systemStatusReplicaSchema } from './generated/ops'
import { workloadGatewaySessionSchema, workloadVolumeStatusSchema } from './generated/workloads'

const alert = {
  id: '11111111-1111-4111-8111-111111111111',
  kind: 'device.dependencies_broken',
  box: 'AutomationsAndDevices',
  lifecycle: 'Condition',
  severity: 'Error',
  state: 'Open',
  active: true,
  message: 'A device dependency is broken',
  fixHint: null,
  repairFlowId: null,
  docsPath: null,
  docsUrl: null,
  fixRoute: '/app/devices/22222222-2222-4222-8222-222222222222',
  parameters: { deviceId: '22222222-2222-4222-8222-222222222222' },
  pluginInstanceId: null,
  occurrence: 1,
  occurrenceCount: 1,
  firstSeenAtUtc: '2026-10-09T10:00:00Z',
  lastSeenAtUtc: '2026-10-09T10:00:00Z',
  resolvedAtUtc: null,
  attentionEpoch: 1,
  attentionSinceUtc: '2026-10-09T10:00:00Z',
  needsAttention: true,
  suppressed: false,
  acknowledged: false,
  acknowledgedBy: null,
  acknowledgedAtUtc: null,
  suppressions: [{ mode: 'Snoozed', severity: 'Error', untilUtc: '2026-10-09T11:00:00Z', setAtUtc: '2026-10-09T10:00:00Z', setBy: null, note: null }],
  canAct: true,
  metadataJson: null,
}

describe('systemStatusSchema', () => {
  it('parses every box detail shape and the alert lists of the alert boxes', () => {
    const status = systemStatusResponseSchema.parse({
      statusLine: 'All clear',
      version: '1.0.0',
      sdkVersion: '1.4.0',
      incomplete: [],
      boxes: [
        { id: 'cluster', state: 'Ok', fact: '1 of 1 replica running', detail: { replicas: [{
          replicaId: 'reeve-host-a', bootState: 'Running', consecutiveFailures: 0, lastFailureUtc: null,
          lastFailureReason: null, buildVersion: '1.0.0', safeMode: false, safeModeReason: null,
          reportedAtUtc: '2026-10-09T10:00:00Z', expectedToReport: true,
        }] } },
        { id: 'plugins', state: 'Attention', fact: '1 faulted', detail: {
          faults: [{ replicaId: 'reeve-host-a', instanceId: '33333333-3333-4333-8333-333333333333', pluginTypeId: 'example.plugin', message: 'Plugin fault' }],
          waitingForSecrets: [{ replicaId: 'reeve-host-a', instanceId: '44444444-4444-4444-8444-444444444444', reason: 'Secret is unavailable' }],
        } },
        { id: 'workloads', state: 'Ok', fact: '1 workload · 1 volume', detail: {
          workloads: [{ id: '55555555-5555-4555-8555-555555555555', state: 'Healthy', needsAttention: false,
            pluginInstanceId: '99999999-9999-4999-8999-999999999999', workloadId: 'matter-server', displayName: 'Matter server' }],
          volumes: [{ workloadInstanceId: '55555555-5555-4555-8555-555555555555', providerAvailable: true, message: null,
            volumes: [{ volumeId: 'data', mountPath: '/data', requestedSize: '1Gi', actualCapacity: '1Gi',
              storageClassName: 'fast', resizeState: 'stable', resizeMessage: null }] }],
          volumesAwaitingDecision: 0,
        } },
        { id: 'gateway', state: 'Ok', fact: '0 live sessions', detail: {
          liveSessions: [{ instanceId: '66666666-6666-4666-8666-666666666666', sessionId: '77777777-7777-4777-8777-777777777777',
            appVersion: '1.0.0', specHash: 'sha256:abc', connectedAtUtc: '2026-10-09T10:00:00Z', lastActivityUtc: '2026-10-09T10:00:01Z' }],
          liveSessionCount: 1,
          recentHandshakeFailures: [{ instanceId: '88888888-8888-4888-8888-888888888888', lastAttemptState: 'Rejected',
            lastAttemptDetail: 'Version mismatch', lastAttemptAtUtc: '2026-10-09T09:00:00Z',
            lastDisconnectCause: 'ProtocolError', lastDisconnectAtUtc: '2026-10-09T09:00:01Z' }],
          lastSeenConnectedFromDiagnostics: 0, totalInstancesWithDiagnostics: 0,
          workloads: [{ workloadInstanceId: '66666666-6666-4666-8666-666666666666', pluginInstanceId: '99999999-9999-4999-8999-999999999999',
            workloadId: 'matter-server', displayName: 'Matter server' }],
        } },
        { id: 'version', state: 'Ok', fact: '1.0.0 on every replica' },
        { id: 'security', state: 'Ok', fact: 'Built-in key ring', detail: {
          posture: 'BuiltIn', activeKekVersion: null, oldestKekVersion: null,
          keyCount: 0, wrappedKeyCount: 0, keysUsingOlderKek: 0,
        } },
        { id: 'secrets', state: 'Ok', fact: '1 of 1 providers healthy', detail: {
          providers: [{ replicaId: 'reeve-host-a', providerId: 'vault', status: 'Healthy', reason: null, checkedAtUtc: '2026-10-09T10:00:00Z' }],
          unresolvedSecretReferences: 0, unresolvedSecretReferencesScannedAtUtc: '2026-10-09T10:00:00Z',
        } },
        { id: 'certificates', state: 'Ok', fact: '1 certificate', detail: { certificates: [{
          source: 'Tls:TrustedCaCertificates', subject: 'CN=Example', issuer: 'CN=Example CA', thumbprint: 'abc123',
          notBeforeUtc: '2026-01-01T00:00:00Z', notAfterUtc: '2027-01-01T00:00:00Z',
          valid: true, expired: false, expiresWithin30Days: false,
        }] } },
        { id: 'automations', state: 'Attention', fact: '1 item needs attention', detail: null, alerts: [alert] },
        { id: 'devices', state: 'Attention', fact: '1 item needs attention', detail: null, alerts: [alert] },
        { id: 'egress', state: 'Ok', fact: 'No items need attention', detail: null, alerts: [] },
      ],
    })

    expect(status.boxes.map(box => box.id)).toHaveLength(11)
    expect(status.boxes.find(box => box.id === 'devices')?.alerts).toEqual([alert])
    expect(status.boxes.find(box => box.id === 'egress')?.alerts).toEqual([])
    expect(status.boxes.find(box => box.id === 'cluster')?.alerts).toBeUndefined()
    expect(() => systemStatusBoxSchema.parse({ id: 'devices', state: 'Attention', fact: '1 item needs attention', alerts: [{ alert: {} }] })).toThrow()
    expect(workloadVolumeStatusSchema.parse({
      volumeId: 'data', mountPath: '/data', requestedSize: null, actualCapacity: null,
      storageClassName: null, resizeState: 'stable', resizeMessage: null, extra: true,
    })).not.toHaveProperty('extra')
    expect(() => workloadGatewaySessionSchema.parse({
      instanceId: '66666666-6666-4666-8666-666666666666', sessionId: '77777777-7777-4777-8777-777777777777',
      appVersion: '1.0.0', specHash: 'sha256:abc', connectedAtUtc: null, lastActivityUtc: '2026-10-09T10:00:01Z',
    })).toThrow()
  })

  it('reads a replica from a pod that omits expectedToReport', () => {
    const replica = systemStatusReplicaSchema.parse({
      replicaId: 'reeve-host-a', bootState: 'Running', consecutiveFailures: 0, lastFailureUtc: null,
      lastFailureReason: null, buildVersion: '1.0.0', safeMode: false, safeModeReason: null, reportedAtUtc: null,
    })

    expect(replica.expectedToReport).toBeUndefined()
  })

  it('reads the applied snapshots of a response', () => {
    const snapshot = {
      feature: 'egress', declaredSha: 'a'.repeat(64), active: { version: 1, sha: 'a'.repeat(64), activatedAtUtc: '2026-10-09T10:00:00Z' },
      pending: null, effects: null, released: null, replicas: [{ replicaId: 'r1', declaredSha: 'a'.repeat(64), error: null }],
    }
    const base = { statusLine: 'All clear', version: '1', sdkVersion: '1.4.0', incomplete: [], boxes: [] }

    expect(systemStatusResponseSchema.safeParse({ ...base, appliedSnapshots: [snapshot] }).success).toBe(true)
    expect(systemStatusResponseSchema.safeParse({ ...base }).success).toBe(true)
  })

  it('reads a pending declaration, failing effects and a release as three separate states of one feature', () => {
    const snapshot = {
      feature: 'egress', declaredSha: 'b'.repeat(64), active: null,
      pending: { sha: 'b'.repeat(64), code: 'fleet_not_agreed', reason: 'Replica r2 does not declare egress.', sinceUtc: '2026-10-09T10:00:00Z' },
      effects: { error: 'The activation effects failed.', failingSinceUtc: '2026-10-09T10:05:00Z' },
      released: { replicaId: 'r2', atUtc: '2026-10-09T09:00:00Z' },
      replicas: [],
    }
    const base = { statusLine: 'All clear', version: '1', sdkVersion: '1.4.0', incomplete: [], boxes: [] }

    const parsed = systemStatusResponseSchema.parse({ ...base, appliedSnapshots: [snapshot] })

    expect(parsed.appliedSnapshots?.[0].pending?.reason).toBe('Replica r2 does not declare egress.')
    expect(parsed.appliedSnapshots?.[0].effects?.error).toBe('The activation effects failed.')
    expect(parsed.appliedSnapshots?.[0].released?.replicaId).toBe('r2')
  })

})
