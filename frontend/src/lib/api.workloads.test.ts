import { describe, it, expect, beforeAll, afterAll, beforeEach } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'
import type {
  RelocateExecuteResponse,
  RelocatePlanResponse,
  WorkloadInstanceCommandResponse,
  WorkloadTokenRotateResponse,
} from '../contracts/generated/workloads'
import type {
  RetainedVolumeListResponse,
  RetainedVolumePurgeResponse,
  WorkloadArtifactResponse,
  WorkloadInstanceListResponse,
  WorkloadLogsResponse,
  WorkloadSettingsResponse,
  WorkloadProviderProbeResult,
  WorkloadSessionDiagnosticsResponse,
  WorkloadUpdateDiffResponse,
  WorkloadUpdateIntentDetailResponse,
  WorkloadUpdateParkedResponse,
  WorkloadUpdateStatusResponse,
} from '../contracts/generated/workloads'

let capturedUrl: string | null = null

const instanceListResponse: WorkloadInstanceListResponse = { instances: [], pluginHealth: [] }
const retainedVolumeListResponse: RetainedVolumeListResponse = { items: [] }
const logsResponse: WorkloadLogsResponse = { providerAvailable: false, lines: [], truncated: false, message: null }
const probeResponse: WorkloadProviderProbeResult = {
  provider: 'kubernetes',
  probeAvailable: false,
  message: null,
  canListNodes: null,
  storageClasses: null,
  psaEnforcementLabels: null,
  apiServerReachable: null,
  connectionFailed: null,
  dockerApiVersion: null,
  registryPullAuthResult: null,
  gatewayReachable: null,
  webSocketUpgradeSupported: null,
  warnings: null,
}

const server = setupServer(
  http.get('/api/workloads', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(instanceListResponse)
  }),
  http.get('/api/workloads/retained-volumes', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(retainedVolumeListResponse)
  }),
  http.get('/api/workloads/:id/logs', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(logsResponse)
  }),
  http.post('/api/integrations/workload-orchestrator/test', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(probeResponse)
  }),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())
beforeEach(() => {
  capturedUrl = null
})

describe('apiClient.workloads route/query construction', () => {
  it('list() with no filter hits /api/workloads with no pluginInstanceId query', async () => {
    await apiClient.workloads.list()
    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/workloads')
    expect(url.searchParams.has('pluginInstanceId')).toBe(false)
  })

  it('list(pluginInstanceId) appends the encoded pluginInstanceId query', async () => {
    await apiClient.workloads.list('plugin instance/42')
    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/workloads')
    expect(url.searchParams.get('pluginInstanceId')).toBe('plugin instance/42')
  })

  it('retainedVolumes(pluginTypeId) sends the encoded pluginTypeId query', async () => {
    await apiClient.workloads.retainedVolumes('acme/foo bar')
    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/workloads/retained-volumes')
    expect(url.searchParams.get('pluginTypeId')).toBe('acme/foo bar')
    expect(capturedUrl).toContain('pluginTypeId=acme%2Ffoo%20bar')
  })

  it('logs() omits tailLines/previous when no options given', async () => {
    await apiClient.workloads.logs('wl-1')
    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/workloads/wl-1/logs')
    expect(url.searchParams.has('tailLines')).toBe(false)
    expect(url.searchParams.has('previous')).toBe(false)
  })

  it('logs() serialises tailLines and previous when supplied', async () => {
    await apiClient.workloads.logs('wl-1', { tailLines: 500, previous: true })
    const url = new URL(capturedUrl!)
    expect(url.searchParams.get('tailLines')).toBe('500')
    expect(url.searchParams.get('previous')).toBe('true')
  })

  it('logs() names the replica only when one is asked for', async () => {
    await apiClient.workloads.logs('wl-1')
    expect(new URL(capturedUrl!).searchParams.has('replica')).toBe(false)

    await apiClient.workloads.logs('wl-1', { replica: 'pool-a' })
    expect(new URL(capturedUrl!).searchParams.get('replica')).toBe('pool-a')
  })

  it('orchestratorSettings.test() omits the provider query when none is given', async () => {
    await apiClient.workloads.orchestratorSettings.test()
    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/integrations/workload-orchestrator/test')
    expect(url.searchParams.has('provider')).toBe(false)
  })

  it('orchestratorSettings.test({provider}) sends the provider override query', async () => {
    await apiClient.workloads.orchestratorSettings.test({ provider: 'manual' })
    const url = new URL(capturedUrl!)
    expect(url.searchParams.get('provider')).toBe('manual')
  })
})

const GUID = '11111111-1111-4111-8111-111111111111'
const GUID2 = '22222222-2222-4222-8222-222222222222'

let lastWorkloadsCall: { method: string; url: string; body: unknown } | null = null

const settingsResponse: WorkloadSettingsResponse = {
  effectiveProvider: 'kubernetes',
  autoDetected: false,
  providers: [],
  workloadProviders: { providers: {} },
  workloadOrchestrator: { provider: 'kubernetes', mirrors: [] },
  reconciliationPaused: false,
}
const commandResponse: WorkloadInstanceCommandResponse = { workloadInstanceId: GUID, state: 'Deploying', message: null }
const purgeResponse: RetainedVolumePurgeResponse = { id: GUID, purgedAtUtc: '2026-07-08T10:00:00Z' }
const tokenRotateResponse: WorkloadTokenRotateResponse = {
  rawToken: 'rwt_abc',
  token: {
    id: GUID,
    instanceId: GUID2,
    prefix: 'rwt_ab',
    createdAtUtc: '2026-07-08T10:00:00Z',
    expiresAtUtc: null,
    revokedAtUtc: null,
    isActive: true,
  },
}
const artifactResponse: WorkloadArtifactResponse = {
  instanceId: GUID,
  format: 'compose',
  externalGatewayUrl: 'wss://gw/ws',
  externalGatewayUrlWarnings: [],
  tokenRevealed: false,
  workloads: [],
}
const sessionDiagnosticsResponse: WorkloadSessionDiagnosticsResponse = {
  instanceId: GUID,
  lastAttemptState: null,
  lastAttemptAtUtc: null,
  lastAttemptDetail: null,
  lastDisconnectCause: null,
  lastDisconnectAtUtc: null,
  lastDisconnectDetail: null,
  updatedAtUtc: null,
  curlProbe: 'curl --include ... <REEVE_WORKLOAD_TOKEN>',
}
const relocatePlanResponse: RelocatePlanResponse = {
  workloadInstanceId: GUID,
  newNodeSelector: {},
  nodeBoundVolumes: [],
  unverifiedVolumes: [],
}
const relocateExecuteResponse: RelocateExecuteResponse = {
  workloadInstanceId: GUID,
  newNodeSelector: {},
  nodeBoundVolumes: [],
  redeployTriggered: true,
}
const updateDiffResponse: WorkloadUpdateDiffResponse = {
  ok: true,
  error: null,
  pluginInstanceId: GUID,
  fromVersion: '1.0.0',
  toVersion: '2.0.0',
  workloads: [],
  addedWorkloadIds: [],
  removedWorkloadIds: [],
  anySecurityEscalation: false,
  anyProtocolFloorRaised: false,
  anyProtocolUnparseable: false,
  anyNewRequiredParameters: false,
  anyAddedWorkloadRequiresApproval: false,
  anyApiSchemaChanged: false,
  anyApiSchemaUnparseable: false,
  requiresApprove: false,
  informationalNotes: [],
  instances: [],
}
const updateStatusResponse: WorkloadUpdateStatusResponse = { pluginInstanceId: GUID, activeIntentId: null, intents: [] }
const updateIntentResponse: WorkloadUpdateIntentDetailResponse = {
  id: GUID,
  pluginInstanceId: GUID2,
  fromVersion: '1.0.0',
  walkFault: null,
  walkFaultSinceUtc: null,
  toVersion: '2.0.0',
  phase: 'Applying',
  currentStage: 'stage.apply',
  direction: 'Forward',
  outcome: 'InProgress',
  isTerminal: false,
  error: null,
  createdAtUtc: '2026-07-08T10:00:00Z',
  phaseEnteredAtUtc: '2026-07-08T10:00:00Z',
  completedAtUtc: null,
  pointOfNoReturn: null,
  fromDigests: {},
  toDigests: {},
  steps: [],
  evidence: null,
  currentStageStatus: null,
  cohortSize: 1,
}
const updateParkedResponse: WorkloadUpdateParkedResponse = {
  pluginInstanceId: GUID,
  pendingApprovalVersion: '2.0.0',
  parkReasons: [],
  detectedAtUtc: '2026-07-08T09:00:00Z',
}

async function capture(request: Request) {
  const method = request.method
  const url = request.url
  let body: unknown = null
  const text = await request.text()
  if (text) {
    try {
      body = JSON.parse(text)
    } catch {
      body = text
    }
  }
  lastWorkloadsCall = { method, url, body }
}

const workloadsServer = setupServer(
  http.put('/api/integrations/workload-orchestrator/providers/:provider', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(settingsResponse)
  }),
  http.put('/api/integrations/workload-orchestrator/selection', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(settingsResponse)
  }),
  http.put('/api/integrations/workload-orchestrator/reconciliation-paused', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(settingsResponse)
  }),
  http.post('/api/workloads/:id/restart', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(commandResponse)
  }),
  http.post('/api/workloads/:id/redeploy', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(commandResponse)
  }),
  http.post('/api/workloads/:id/pause', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(commandResponse)
  }),
  http.post('/api/workloads/:id/resume', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(commandResponse)
  }),
  http.put('/api/workloads/:id/parameters', async ({ request }) => {
    await capture(request)
    return new HttpResponse(null, { status: 200 })
  }),
  http.post('/api/workloads/:id/observe-only', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(commandResponse)
  }),
  http.post('/api/workloads/:id/rotate-token', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(tokenRotateResponse)
  }),
  http.get('/api/workloads/:id/artifacts', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(artifactResponse)
  }),
  http.post('/api/workloads/:id/artifacts/reveal', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(artifactResponse)
  }),
  http.get('/api/workloads/:id/session-diagnostics', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(sessionDiagnosticsResponse)
  }),
  http.post('/api/workloads/:id/relocate/plan', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(relocatePlanResponse)
  }),
  http.post('/api/workloads/:id/relocate/execute', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(relocateExecuteResponse)
  }),
  http.post('/api/workloads/retained-volumes/:id/purge', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(purgeResponse)
  }),
  http.post('/api/workloads/retained-volumes/:id/reattach', async ({ request }) => {
    await capture(request)
    return new HttpResponse(null, { status: 204 })
  }),
  http.get('/api/workloads/retained-volumes', async ({ request }) => {
    await capture(request)
    return HttpResponse.json({ items: [] })
  }),
  http.get('/api/workloads/updates/preview', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(updateDiffResponse)
  }),
  http.get('/api/workloads/updates/parked', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(updateParkedResponse)
  }),
  http.get('/api/workloads/updates/:intentId', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(updateIntentResponse)
  }),
  http.get('/api/workloads/updates', async ({ request }) => {
    await capture(request)
    return HttpResponse.json(updateStatusResponse)
  }),
)

describe('apiClient.workloads route, verb and body construction', () => {
  beforeAll(() => workloadsServer.listen({ onUnhandledFrame: 'error' }))
  afterAll(() => workloadsServer.close())
  beforeEach(() => {
    lastWorkloadsCall = null
  })

  it('orchestratorSettings.saveProvider() PUTs the bare entry to the provider route', async () => {
    await apiClient.workloads.orchestratorSettings.saveProvider('docker', { socketUri: 'unix:///x', gatewayUrl: null })
    expect(lastWorkloadsCall!.method).toBe('PUT')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/integrations/workload-orchestrator/providers/docker')
    expect(lastWorkloadsCall!.body).toEqual({ socketUri: 'unix:///x', gatewayUrl: null })
  })

  it('orchestratorSettings.saveSelection() PUTs the selection record to the selection route', async () => {
    const selection = { provider: 'manual', mirrors: [] }
    await apiClient.workloads.orchestratorSettings.saveSelection(selection)
    expect(lastWorkloadsCall!.method).toBe('PUT')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/integrations/workload-orchestrator/selection')
    expect(lastWorkloadsCall!.body).toEqual(selection)
  })

  it('orchestratorSettings.setReconciliationPaused() PUTs { paused } and parses the combined response', async () => {
    const parsed = await apiClient.workloads.orchestratorSettings.setReconciliationPaused(true)
    expect(lastWorkloadsCall!.method).toBe('PUT')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/integrations/workload-orchestrator/reconciliation-paused')
    expect(lastWorkloadsCall!.body).toEqual({ paused: true })
    expect(parsed.reconciliationPaused).toBe(false)
  })

  it('restart() POSTs to /api/workloads/{id}/restart', async () => {
    await apiClient.workloads.restart('wl-1')
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/restart')
  })

  it('redeploy() POSTs to /api/workloads/{id}/redeploy', async () => {
    await apiClient.workloads.redeploy('wl-1')
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/redeploy')
  })

  it('pause() POSTs to /api/workloads/{id}/pause', async () => {
    await apiClient.workloads.pause('wl-1')
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/pause')
  })

  it('resume() POSTs to /api/workloads/{id}/resume', async () => {
    await apiClient.workloads.resume('wl-1')
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/resume')
  })

  it('updateParameters() PUTs the parameter map to /api/workloads/{id}/parameters', async () => {
    await apiClient.workloads.updateParameters('wl-1', { parameters: { HOST: '0.0.0.0', OPT: null } })
    expect(lastWorkloadsCall!.method).toBe('PUT')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/parameters')
    expect(lastWorkloadsCall!.body).toEqual({ parameters: { HOST: '0.0.0.0', OPT: null } })
  })

  it('setObserveOnly() POSTs the observeOnly flag under that exact key', async () => {
    await apiClient.workloads.setObserveOnly('wl-1', true)
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/observe-only')
    expect(lastWorkloadsCall!.body).toEqual({ observeOnly: true })
  })

  it('rotateToken() POSTs to /api/workloads/{id}/rotate-token', async () => {
    const res = await apiClient.workloads.rotateToken('wl-1')
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/rotate-token')
    expect(res.rawToken).toBe('rwt_abc')
  })

  it('artifacts() GETs with the required format and no reveal', async () => {
    await apiClient.workloads.artifacts('wl-1', { format: 'helm-values' })
    const url = new URL(lastWorkloadsCall!.url)
    expect(lastWorkloadsCall!.method).toBe('GET')
    expect(url.pathname).toBe('/api/workloads/wl-1/artifacts')
    expect(url.searchParams.get('format')).toBe('helm-values')
    expect(url.searchParams.has('revealToken')).toBe(false)
  })

  it('revealArtifacts() POSTs to /api/workloads/{id}/artifacts/reveal with the format', async () => {
    await apiClient.workloads.revealArtifacts('wl-1', { format: 'env' })
    const url = new URL(lastWorkloadsCall!.url)
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(url.pathname).toBe('/api/workloads/wl-1/artifacts/reveal')
    expect(url.searchParams.get('format')).toBe('env')
  })

  it('sessionDiagnostics() GETs /api/workloads/{id}/session-diagnostics', async () => {
    await apiClient.workloads.sessionDiagnostics('wl-1')
    expect(lastWorkloadsCall!.method).toBe('GET')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/session-diagnostics')
  })

  it('relocate.plan() POSTs the nodeSelector body to /relocate/plan', async () => {
    await apiClient.workloads.relocate.plan('wl-1', { nodeSelector: { 'kubernetes.io/hostname': 'node-b' } })
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/relocate/plan')
    expect(lastWorkloadsCall!.body).toEqual({ nodeSelector: { 'kubernetes.io/hostname': 'node-b' } })
  })

  it('relocate.execute() POSTs the selector body to /relocate/execute', async () => {
    await apiClient.workloads.relocate.execute('wl-1', { nodeSelector: {} })
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe('/api/workloads/wl-1/relocate/execute')
    expect(lastWorkloadsCall!.body).toEqual({ nodeSelector: {} })
  })

  it('retainedVolumes.listAll() GETs the retained-volumes route with NO pluginTypeId query', async () => {
    await apiClient.workloads.retainedVolumes.listAll()
    const url = new URL(lastWorkloadsCall!.url)
    expect(lastWorkloadsCall!.method).toBe('GET')
    expect(url.pathname).toBe('/api/workloads/retained-volumes')
    expect(url.searchParams.has('pluginTypeId')).toBe(false)
  })

  it('retainedVolumes.purge(id) POSTs to /retained-volumes/{id}/purge', async () => {
    const res = await apiClient.workloads.retainedVolumes.purge(GUID)
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe(`/api/workloads/retained-volumes/${GUID}/purge`)
    expect(res.id).toBe(GUID)
  })

  it('retainedVolumes.reattach(id) POSTs to /retained-volumes/{id}/reattach and parses a 204', async () => {
    const res = await apiClient.workloads.retainedVolumes.reattach(GUID)
    expect(lastWorkloadsCall!.method).toBe('POST')
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe(`/api/workloads/retained-volumes/${GUID}/reattach`)
    expect(res).toBeUndefined()
  })

  it('retainedVolumes(pluginTypeId) STILL works (wizard method, callable-with-namespace)', async () => {
    await apiClient.workloads.retainedVolumes('acme/foo')
    const url = new URL(lastWorkloadsCall!.url)
    expect(url.pathname).toBe('/api/workloads/retained-volumes')
    expect(url.searchParams.get('pluginTypeId')).toBe('acme/foo')
  })

  it('updates.preview() GETs the diff with pluginInstanceId + toVersion query', async () => {
    await apiClient.workloads.updates.preview({ moduleInstanceId: GUID, toVersion: '2.0.0' })
    const url = new URL(lastWorkloadsCall!.url)
    expect(lastWorkloadsCall!.method).toBe('GET')
    expect(url.pathname).toBe('/api/workloads/updates/preview')
    expect(url.searchParams.get('pluginInstanceId')).toBe(GUID)
    expect(url.searchParams.get('toVersion')).toBe('2.0.0')
  })

  it('updates.list(pluginInstanceId) GETs /api/workloads/updates with the encoded query', async () => {
    await apiClient.workloads.updates.list('plugin/42')
    const url = new URL(lastWorkloadsCall!.url)
    expect(url.pathname).toBe('/api/workloads/updates')
    expect(url.searchParams.get('pluginInstanceId')).toBe('plugin/42')
  })

  it('updates.detail(intentId) GETs /api/workloads/updates/{intentId}', async () => {
    await apiClient.workloads.updates.detail(GUID)
    expect(new URL(lastWorkloadsCall!.url).pathname).toBe(`/api/workloads/updates/${GUID}`)
  })

  it('updates.parked(pluginInstanceId) GETs /api/workloads/updates/parked with the query', async () => {
    const res = await apiClient.workloads.updates.parked(GUID)
    const url = new URL(lastWorkloadsCall!.url)
    expect(url.pathname).toBe('/api/workloads/updates/parked')
    expect(url.searchParams.get('pluginInstanceId')).toBe(GUID)
    expect(res?.pendingApprovalVersion).toBe('2.0.0')
  })

  it('updates.parked() maps a 204 (nothing parked) to exactly null (never undefined)', async () => {
    workloadsServer.use(
      http.get('/api/workloads/updates/parked', async ({ request }) => {
        await capture(request)
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const res = await apiClient.workloads.updates.parked(GUID)
    expect(res).toBeNull()
    expect(res).not.toBeUndefined()
  })
})
