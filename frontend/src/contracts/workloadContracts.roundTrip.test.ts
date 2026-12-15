import { describe, expect, it } from 'vitest'
import { workloadOrchestratorSettingsWritableSchema } from './workloadContracts'
import {
  workloadSettingsRefusalResponseSchema,
  workloadSettingsResponseSchema,
  retainedVolumePurgeResponseSchema,
  workloadCommandConflictResponseSchema,
  workloadProviderSwitchBlockedResponseSchema,
  workloadArtifactResponseSchema,
  workloadGatewaySettingsSchema,
  workloadSessionDiagnosticsResponseSchema,
  workloadUpdateDiffResponseSchema,
  workloadUpdateStatusResponseSchema,
  workloadUpdateIntentResponseSchema,
  workloadUpdateParkedResponseSchema,
  workloadInstanceCommandResponseSchema,
  workloadParameterEditRequestSchema,
  workloadTokenRotateResponseSchema,
  relocatePlanResponseSchema,
  relocateExecuteResponseSchema,
} from './generated/workloads'

const GUID = '11111111-1111-4111-8111-111111111111'
const GUID2 = '22222222-2222-4222-8222-222222222222'

describe('Workload contracts — populated round-trips (barrel import exercises the guid cycle)', () => {
  it('writable settings tree parses the full provider tree incl. registry secrets + mirrors', () => {
    const parsed = workloadOrchestratorSettingsWritableSchema.parse({
      provider: 'kubernetes',
      providers: {
        kubernetes: {
          namespace: 'reeve',
          defaultStorageClassName: 'fast',
          imagePullSecretName: 'pull',
          allowUnsupportedOverrides: false,
        },
        docker: {
          socketUri: 'unix:///var/run/docker.sock',
          networkName: 'reeve-net',
          volumeNamePrefix: 'reeve_',
          registryCredentials: [{ hostPattern: 'registry.example.com:5000', username: 'ci', token: '***' }],
        },
        manual: {},
      },
      mirrors: [{ matchRegistry: 'docker.io', mirrorRegistry: 'mirror.example' }],
      reconciliationPaused: true,
      allowUnpinnedImages: false,
    })
    expect(parsed.provider).toBe('kubernetes')
    expect(parsed.providers?.docker?.registryCredentials?.[0]?.token).toBe('***')
    expect(parsed.mirrors?.[0]?.mirrorRegistry).toBe('mirror.example')
  })

  it('writable settings accepts an explicit null provider (auto-detect sentinel)', () => {
    const parsed = workloadOrchestratorSettingsWritableSchema.parse({ provider: null })
    expect(parsed.provider).toBeNull()
  })

  it('gateway settings parse the all-null body but REJECT one that omits a URL', () => {
    const allNull = { dockerGatewayUrl: null, kubernetesGatewayUrl: null, manualExternalGatewayUrl: null }
    expect(workloadGatewaySettingsSchema.parse(allNull)).toEqual(allNull)
    expect(
      workloadGatewaySettingsSchema.safeParse({ dockerGatewayUrl: 'ws://host:8080', kubernetesGatewayUrl: null })
        .success,
    ).toBe(false)
  })

  it('settings response carries both records and the pause', () => {
    const parsed = workloadSettingsResponseSchema.parse({
      effectiveProvider: 'manual',
      autoDetected: false,
      providers: [],
      workloadProviders: { providers: { manual: { externalGatewayUrl: 'wss://x' } } },
      workloadOrchestrator: { provider: 'manual', allowUnpinnedImages: false, mirrors: [] },
      reconciliationPaused: true,
    })
    expect(parsed.workloadProviders.providers.manual).toEqual({ externalGatewayUrl: 'wss://x' })
    expect(parsed.reconciliationPaused).toBe(true)
  })

  it('in-use refusal parses entries with their instances and retained volumes', () => {
    const parsed = workloadSettingsRefusalResponseSchema.parse({
      code: 'provider_in_use',
      message: 'in use',
      currentProvider: null,
      requestedProvider: null,
      blockingInstances: [],
      entries: [
        {
          provider: 'kubernetes',
          reason: 'one instance and one retained volume',
          instances: [{ id: GUID, pluginTypeId: 'p', workloadId: 'w' }],
          volumes: [{ id: GUID2, pluginTypeId: 'p', workloadId: 'w', volumeId: 'data' }],
        },
      ],
    })
    expect(parsed.entries[0].volumes[0].volumeId).toBe('data')
    expect(parsed.blockingInstances).toEqual([])
  })

  it('retained-volume purge response parses id (guid) + purgedAtUtc', () => {
    const parsed = retainedVolumePurgeResponseSchema.parse({ id: GUID, purgedAtUtc: '2026-07-08T10:00:00Z' })
    expect(parsed.id).toBe(GUID)
  })

  it('command-conflict response parses both guids + the active intent id', () => {
    const parsed = workloadCommandConflictResponseSchema.parse({
      workloadInstanceId: GUID,
      activeIntentId: GUID2,
      message: 'An update intent is active.',
    })
    expect(parsed.activeIntentId).toBe(GUID2)
  })

  it('provider-switch-blocked response parses the blocking-instance list', () => {
    const parsed = workloadProviderSwitchBlockedResponseSchema.parse({
      currentProvider: 'kubernetes',
      requestedProvider: 'manual',
      blockingInstances: [{ id: GUID, pluginTypeId: 'acme/foo', workloadId: 'main' }],
      message: 'Live instances remain on kubernetes.',
    })
    expect(parsed.blockingInstances[0]?.id).toBe(GUID)
    expect(parsed.requestedProvider).toBe('manual')
  })

  it('lifecycle-command response (controller-local, camelCase) parses id + resulting state', () => {
    const parsed = workloadInstanceCommandResponseSchema.parse({ workloadInstanceId: GUID, state: 'Deploying', message: null })
    expect(parsed.state).toBe('Deploying')
  })

  it('parameter-edit request parses a string|null value map (masked + cleared entries)', () => {
    const parsed = workloadParameterEditRequestSchema.parse({
      parameters: { HOST: '0.0.0.0', PASSWORD: '***', OPTIONAL: null },
    })
    expect(parsed.parameters?.OPTIONAL).toBeNull()
    expect(parsed.parameters?.PASSWORD).toBe('***')
  })

  it('token-rotate response parses the raw token + nested token metadata (both guids)', () => {
    const parsed = workloadTokenRotateResponseSchema.parse({
      rawToken: 'rwt_abc123',
      token: {
        id: GUID,
        instanceId: GUID2,
        prefix: 'rwt_abc',
        createdAtUtc: '2026-07-08T10:00:00Z',
        expiresAtUtc: null,
        revokedAtUtc: null,
        isActive: true,
      },
    })
    expect(parsed.rawToken).toBe('rwt_abc123')
    expect(parsed.token.instanceId).toBe(GUID2)
  })

  it('artifact response parses per-workload rendered artifacts incl. an isolated render error', () => {
    const parsed = workloadArtifactResponseSchema.parse({
      instanceId: GUID,
      format: 'kubernetes',
      externalGatewayUrl: 'wss://gw/ws',
      externalGatewayUrlWarnings: ['plain ws:// used'],
      tokenRevealed: true,
      workloads: [
        {
          workloadId: 'main',
          format: 'kubernetes',
          primaryContent: 'apiVersion: v1',
          error: null,
          secretOneLiner: 'kubectl create secret ...',
          notes: ['chmod 600'],
        },
        {
          workloadId: 'sidecar',
          format: 'kubernetes',
          primaryContent: '',
          error: 'bad pointer in unsupportedPodPatch',
          secretOneLiner: null,
          notes: [],
        },
      ],
    })
    expect(parsed.workloads).toHaveLength(2)
    expect(parsed.workloads[1]?.error).toContain('bad pointer')
  })

  it('session-diagnostics response parses a never-connected instance (nullable attempt/disconnect)', () => {
    const parsed = workloadSessionDiagnosticsResponseSchema.parse({
      instanceId: GUID,
      lastAttemptState: null,
      lastAttemptAtUtc: null,
      lastAttemptDetail: null,
      lastDisconnectCause: null,
      lastDisconnectAtUtc: null,
      lastDisconnectDetail: null,
      updatedAtUtc: null,
      curlProbe: 'curl --include ... <REEVE_WORKLOAD_TOKEN>',
    })
    expect(parsed.curlProbe).toContain('<REEVE_WORKLOAD_TOKEN>')
    expect(parsed.lastAttemptState).toBeNull()
  })

  const nodeBoundVolume = {
    volumeId: 'state',
    criticality: 'Critical',
    description: 'holds the pairing keys',
    pvcName: 'pvc-state',
    boundNode: 'node-a',
  }

  it('relocate plan response parses the node-bound volume list', () => {
    const parsed = relocatePlanResponseSchema.parse({
      workloadInstanceId: GUID,
      newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
      nodeBoundVolumes: [nodeBoundVolume],
      unverifiedVolumes: [],
    })
    expect(parsed.nodeBoundVolumes[0]?.boundNode).toBe('node-a')
  })

  it('relocate plan response refuses a node-bound volume without its node', () => {
    const withoutNode: Partial<typeof nodeBoundVolume> = { ...nodeBoundVolume }
    delete withoutNode.boundNode
    expect(
      relocatePlanResponseSchema.safeParse({
        workloadInstanceId: GUID,
        newNodeSelector: {},
        nodeBoundVolumes: [withoutNode],
      }).success,
    ).toBe(false)
  })

  it('relocate execute response parses the volumes left on their node', () => {
    const parsed = relocateExecuteResponseSchema.parse({
      workloadInstanceId: GUID,
      newNodeSelector: { 'kubernetes.io/hostname': 'node-b' },
      nodeBoundVolumes: [nodeBoundVolume],
      redeployTriggered: true,
    })
    expect(parsed.nodeBoundVolumes[0]?.pvcName).toBe('pvc-state')
  })

  it('update-diff response parses a populated diff with a per-workload escalation', () => {
    const parsed = workloadUpdateDiffResponseSchema.parse({
      ok: true,
      error: null,
      pluginInstanceId: GUID,
      fromVersion: '1.0.0',
      toVersion: '2.0.0',
      workloads: [
        {
          workloadId: 'main',
          isAdded: false,
          fromDigest: 'sha256:aaa',
          toDigest: 'sha256:bbb',
          digestChanged: true,
          securityChange: 'Escalation',
          escalations: ['adds hostPath /etc'],
          narrowings: [],
          informationalChanges: ['volume grew'],
          fromProtocolVersion: '3',
          toProtocolVersion: '4',
          protocolFloorRaised: true,
          protocolUnparseable: false,
          addedPrivileges: [],
          apiSchemaChanged: false,
          apiSchemaUnparseable: false,
          fromApiSchema: null,
          toApiSchema: null,
          newRequiredParameters: [],
          addedWorkloadRequiresApproval: false,
          fromResources: null,
          toResources: null,
          resourcesChanged: false,
          operatorResourceOverrides: null,
        },
      ],
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      anySecurityEscalation: true,
      anyProtocolFloorRaised: true,
      anyProtocolUnparseable: false,
      anyApiSchemaChanged: false,
      anyApiSchemaUnparseable: false,
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      requiresApprove: true,
      informationalNotes: ['1 workload added'],
      instances: [],
    })
    expect(parsed.requiresApprove).toBe(true)
    expect(parsed.workloads[0]?.securityChange).toBe('Escalation')
  })

  it('update-diff response parses the FAIL-CLOSED blocked shape (ok=false, empty workloads, null version)', () => {
    const parsed = workloadUpdateDiffResponseSchema.parse({
      ok: false,
      error: 'candidate manifest not resolvable',
      pluginInstanceId: GUID,
      fromVersion: null,
      toVersion: null,
      workloads: [],
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      anyApiSchemaChanged: false,
      anyApiSchemaUnparseable: false,
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      requiresApprove: false,
      informationalNotes: [],
      instances: [],
    })
    expect(parsed.ok).toBe(false)
    expect(parsed.error).toContain('not resolvable')
    expect(parsed.workloads).toHaveLength(0)
  })

  it('update-status response parses active-intent id + intent summaries', () => {
    const parsed = workloadUpdateStatusResponseSchema.parse({
      pluginInstanceId: GUID,
      activeIntentId: GUID2,
      intents: [
        {
          id: GUID2,
          fromVersion: '1.0.0',
          toVersion: '2.0.0',
          phase: 'HealthGate',
          currentStage: null,
          direction: 'Forward',
          outcome: 'InProgress',
          isTerminal: false,
          walkFault: null,
          walkFaultSinceUtc: null,
          error: null,
          createdAtUtc: '2026-07-08T10:00:00Z',
          phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
          completedAtUtc: null,
          stepCount: 2,
          completedStepCount: 1,
        },
      ],
    })
    expect(parsed.activeIntentId).toBe(GUID2)
    expect(parsed.intents[0]?.phase).toBe('HealthGate')
  })

  it('update-status response accepts a null active-intent id (nothing in flight)', () => {
    const parsed = workloadUpdateStatusResponseSchema.parse({
      pluginInstanceId: GUID,
      activeIntentId: null,
      intents: [],
    })
    expect(parsed.activeIntentId).toBeNull()
  })

  it('update-intent detail parses the digest record maps + steps + parsed rollback evidence', () => {
    const parsed = workloadUpdateIntentResponseSchema.parse({
      id: GUID,
      pluginInstanceId: GUID2,
      fromVersion: '1.0.0',
      toVersion: '2.0.0',
      phase: 'RolledBack',
      currentStage: null,
      direction: 'RollingBack',
      outcome: 'RolledBack',
      isTerminal: true,
      walkFault: null,
      walkFaultSinceUtc: null,
      error: 'health gate failed',
      createdAtUtc: '2026-07-08T10:00:00Z',
      phaseEnteredAtUtc: '2026-07-08T10:05:00Z',
      completedAtUtc: '2026-07-08T10:06:00Z',
      pointOfNoReturn: null,
      fromDigests: { main: 'sha256:aaa', sidecar: null },
      toDigests: { main: 'sha256:bbb' },
      steps: [
        {
          workloadId: 'main',
          step: 'HealthGate',
          state: 'Failed',
          progress: '0/1',
          message: 'not ready',
          appliedSpecHash: 'hash-1',
          degradations: [],
          updatedAtUtc: '2026-07-08T10:05:30Z',
        },
      ],
      evidence: {
        toVersion: '2.0.0',
        capturedAtUtc: '2026-07-08T10:05:45Z',
        workloads: [
          {
            workloadId: 'main',
            previousContainerLogTail: ['line 1', 'line 2'],
            recentEvents: ['BackOff'],
            note: null,
          },
        ],
      },
    })
    expect(parsed.fromDigests.sidecar).toBeNull()
    expect(parsed.evidence?.workloads[0]?.previousContainerLogTail).toHaveLength(2)
  })

  it('update-intent detail parses a healthy active intent with null evidence', () => {
    const parsed = workloadUpdateIntentResponseSchema.parse({
      id: GUID,
      pluginInstanceId: GUID2,
      fromVersion: '1.0.0',
      toVersion: '2.0.0',
      phase: 'Applying',
      currentStage: 'stage.apply',
      direction: 'Forward',
      outcome: 'InProgress',
      isTerminal: false,
      walkFault: null,
      walkFaultSinceUtc: null,
      error: null,
      createdAtUtc: '2026-07-08T10:00:00Z',
      phaseEnteredAtUtc: '2026-07-08T10:01:00Z',
      completedAtUtc: null,
      pointOfNoReturn: null,
      fromDigests: {},
      toDigests: {},
      steps: [],
      evidence: null,
    })
    expect(parsed.evidence ?? null).toBeNull()
  })

  it('parked-update response parses the pending version + reason codes + detection instant', () => {
    const parsed = workloadUpdateParkedResponseSchema.parse({
      pluginInstanceId: GUID,
      pendingApprovalVersion: '2.0.0',
      parkReasons: ['SecurityEscalation', 'ProtocolFloorRaised'],
      detectedAtUtc: '2026-07-08T09:00:00Z',
    })
    expect(parsed.pendingApprovalVersion).toBe('2.0.0')
    expect(parsed.parkReasons).toContain('ProtocolFloorRaised')
  })
})
