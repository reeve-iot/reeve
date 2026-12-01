import { expect, type APIRequestContext, type Page } from '@playwright/test'
import { createdWorkflow, json, portList, setPropertyLiterals, setPropertyNode, saveWorkloadProviderEntry, saveWorkloadSelection, setWorkloadGatewayUrls, waitFor, login as apiLogin, resetDatabase as apiResetDatabase, newApiContext as apiNewApiContext } from './api'
import { ADMIN_USERNAME, ADMIN_PASSWORD } from './env'
import { loginThroughUi } from './ui'
import { createVirtualDevice, ensureVirtualDevicesPlugin, patchVirtualState, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './virtual-devices'
import { request as playwrightRequest } from '@playwright/test'
import { VIRTUAL_DEVICES_BASE_URL } from './env'
import { newVirtualDevicesContext } from './api'

export async function loginAsAdmin(page: Page) {
  return loginThroughUi(page, ADMIN_USERNAME, ADMIN_PASSWORD)
}

export async function login(api: APIRequestContext, userName: string, password?: string) {
  return apiLogin(api, userName, password)
}

export async function resetDatabase(api: APIRequestContext) {
  await apiResetDatabase(api)

  await ensureVirtualDevicesPlugin(api)

  const virtual = await newVirtualDevicesContext()
  await resetVirtualDevices(virtual)
  await virtual.dispose()
}

export async function newApiContext(request: unknown) {
  return apiNewApiContext(request)
}

export async function seedDevice(api: APIRequestContext, deviceType: string, friendlyName: string) {
  const sourceId = `e2e-${deviceType.toLowerCase()}-${Math.random().toString(36).substring(7)}`;
  const virtual = await playwrightRequest.newContext({
    baseURL: VIRTUAL_DEVICES_BASE_URL,
    ignoreHTTPSErrors: true,
    extraHTTPHeaders: { 'content-type': 'application/json' },
  })

  try {
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await createVirtualDevice(virtual, sourceId, friendlyName, deviceType, defaultState(deviceType))
    await resyncVirtualDevices(api, pluginId)
    return waitForDeviceBySourceId(api, sourceId)
  } finally {
    await virtual.dispose()
  }
}

export async function seedComplexWorkflow(api: APIRequestContext, lightId: string, motionId: string) {
  await ensureNotificationsPlugin(api)

  const workflow = await createdWorkflow(
    await api.post('/api/workflows', {
      data: {
        name: 'Motion Light with Time Condition',
        definitionJson: JSON.stringify({
          nodes: [
            { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 0, y: 100 }, configuration: {} },
            {
              id: 'check-time',
              blockTypeId: 'CSharpScript',
              position: { x: 100, y: 100 },
              configuration: {
                Code: [
                  'var hour = Host.Time.GetUtcNow().Hour;',
                  'Output["Condition"] = hour >= 22 || hour < 6;'
                ].join('\n'),
                OutputPorts: portList({ Condition: 'Boolean' })
              }
            },
            {
              id: 'if-late',
              blockTypeId: 'IfElse',
              position: { x: 300, y: 100 },
              configuration: {},
              subCanvases: {
                Then: {
                  nodes: [
                    { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 0, y: 50 }, configuration: {} },
                    setPropertyNode('set-dimmed-on', { x: 50, y: 50 }, 'Boolean'),
                    setPropertyNode('set-dimmed', { x: 50, y: 160 }, 'Number'),
                    {
                      id: 'notify-late',
                      blockTypeId: 'SendNotification',
                      configuration: {
                        Title: 'Late motion',
                        Message: 'Late motion',
                        Level: 'warning',
                      },
                      position: { x: 250, y: 50 },
                    },
                    {
                      id: 'then-out',
                      blockTypeId: 'WorkflowOutput',
                      position: { x: 450, y: 50 },
                      configuration: {},
                    }
                  ],
                  edges: [
                    { id: 'e___workflow_input___set-dimmed-on', sourceNodeId: '__workflow_input__', targetNodeId: 'set-dimmed-on', mappings: setPropertyLiterals(lightId, 'light.isOn', true) },
                    { id: 'e_set-dimmed-on_set-dimmed', sourceNodeId: 'set-dimmed-on', targetNodeId: 'set-dimmed', mappings: setPropertyLiterals(lightId, 'light.brightness', 30) },
                    { id: 'e_set-dimmed_notify-late', sourceNodeId: 'set-dimmed', targetNodeId: 'notify-late', mappings: {} },
                    { id: 'e_notify-late_then-out', sourceNodeId: 'notify-late', targetNodeId: 'then-out', mappings: {} }
                  ]
                },
                Else: {
                  nodes: [
                    { id: '__workflow_input__', blockTypeId: 'WorkflowInput', position: { x: 0, y: 50 }, configuration: {} },
                    setPropertyNode('set-bright-on', { x: 50, y: 50 }, 'Boolean'),
                    setPropertyNode('set-bright', { x: 50, y: 160 }, 'Number'),
                    {
                      id: 'else-out',
                      blockTypeId: 'WorkflowOutput',
                      position: { x: 250, y: 50 },
                      configuration: {},
                    }
                  ],
                  edges: [
                    { id: 'e___workflow_input___set-bright-on', sourceNodeId: '__workflow_input__', targetNodeId: 'set-bright-on', mappings: setPropertyLiterals(lightId, 'light.isOn', true) },
                    { id: 'e_set-bright-on_set-bright', sourceNodeId: 'set-bright-on', targetNodeId: 'set-bright', mappings: setPropertyLiterals(lightId, 'light.brightness', 100) },
                    { id: 'e_set-bright_else-out', sourceNodeId: 'set-bright', targetNodeId: 'else-out', mappings: {} }
                  ]
                }
              }
            },
          ],
          edges: [
            { id: 'e___workflow_input___check-time', sourceNodeId: '__workflow_input__', targetNodeId: 'check-time', mappings: {} },
            { id: 'e_check-time_if-late', sourceNodeId: 'check-time', targetNodeId: 'if-late', mappings: { Condition: { type: 'direct', sourceOutputName: 'Condition' } } }
          ],
        }),
      },
    }),
    'create complex workflow',
  )
  const automation = await json<{ id: string }>(
    await api.post('/api/automations', {
      data: {
        name: 'Motion Light with Time Condition Automation',
        description: 'Functional E2E state-change automation',
        workflowId: workflow.id,
        inputParametersJson: null,
        triggers: [
          {
            triggerTypeId: 'StateChange',
            configurationJson: JSON.stringify({
              deviceId: motionId,
              canonicalCapabilityKey: 'sensor.motionDetected',
              toValue: 'true',
            }),
          },
        ],
      },
    }),
    'create complex automation',
  )

  await expect(await api.put(`/api/automations/${automation.id}/debug`, { data: { isDebugMode: true } }), 'enable automation debug').toBeOK()
  return { workflowId: workflow.id, automationId: automation.id }
}

export async function triggerMotion(virtualApi: APIRequestContext, motionId: string, state: boolean = true) {
  await expect(
    await virtualApi.patch(`/api/devices/${motionId}/state`, {
      data: { motion: state },
    }),
    `trigger motion ${motionId} to ${state}`,
  ).toBeOK()
}

export async function expectVirtualDeviceState(
  virtualApi: APIRequestContext,
  sourceId: string,
  expected: Record<string, unknown>,
  timeoutMs = 5000,
) {
  await waitFor(
    `virtual device ${sourceId} state to match ${JSON.stringify(expected)}`,
    async () => {
      const response = await virtualApi.get(`/api/devices/${sourceId}`)
      if (!response.ok()) return null
      const device = await response.json()
      const actual = device.state ?? device.State
      for (const [key, value] of Object.entries(expected)) {
        if (actual[key] !== value) return null
      }
      return actual
    },
    timeoutMs,
  )
}

export async function driveFeedTriggerUntil(
  virtualApi: APIRequestContext,
  options: {
    triggerSourceId: string
    resetState: Record<string, unknown>
    fireState: Record<string, unknown>
    expectSourceId: string
    expected: Record<string, unknown>
    timeoutMs?: number
  },
) {
  const { triggerSourceId, resetState, fireState, expectSourceId, expected } = options
  const deadline = Date.now() + (options.timeoutMs ?? 90_000)

  let lastError: unknown
  let attempt = 0
  while (Date.now() < deadline) {
    attempt++
    try {
      await expectVirtualDeviceState(virtualApi, expectSourceId, expected, 8_000)
      return
    } catch (error) {
      lastError = error
    }
    await patchVirtualState(virtualApi, triggerSourceId, resetState)
    await expectVirtualDeviceState(virtualApi, triggerSourceId, resetState, 5_000)
    await patchVirtualState(virtualApi, triggerSourceId, fireState)
  }

  throw new Error(
    `feed-driven trigger never fired: ${expectSourceId} did not reach ${JSON.stringify(expected)} ` +
    `after ${attempt} transition(s) of ${triggerSourceId}. Feed-driven triggers are started by a 30s ` +
    `sync loop, so this waited past that window. Last: ${String(lastError).slice(0, 200)}`,
  )
}

export async function getMailhogMessages(virtualApi: APIRequestContext) {
  const mailhogBaseUrl = process.env.E2E_MAILHOG_BASE_URL ?? 'http://127.0.0.1:8025'
  const response = await virtualApi.get(`${mailhogBaseUrl}/api/v2/messages`)
  await expect(response, 'get mailhog messages').toBeOK()
  const body = await response.json() as { items: MailhogMessage[] }
  return body.items
}

export async function clearMailhogMessages(api: APIRequestContext) {
  const mailhogBaseUrl = process.env.E2E_MAILHOG_BASE_URL ?? 'http://127.0.0.1:8025'
  const response = await api.delete(`${mailhogBaseUrl}/api/v1/messages`)
  await expect(response, 'clear mailhog messages').toBeOK()
}

export interface MailhogMessage {
  Content: {
    Headers: Record<string, string[]>
    Body: string
  }
}

export interface WebhookReceiver<TPayload = Record<string, unknown>> {
  url: string
  received: TPayload[]
  poll: (sinceId?: number) => Promise<TPayload[]>
  clear: () => Promise<void>
  close: () => Promise<void>
}

export async function startWebhookReceiver<TPayload = Record<string, unknown>>(
  api: APIRequestContext,
): Promise<WebhookReceiver<TPayload>> {
  const received: TPayload[] = []
  let cursor = 0

  await api.delete('/api/test/webhooks/received')

  const smokeCheck = await api.get('/api/test/webhooks/received')
  if (!smokeCheck.ok()) {
    throw new Error(
      `startWebhookReceiver: GET /api/test/webhooks/received returned ${smokeCheck.status()} — ` +
      `backend container is not the E2E image (backend/Dockerfile, target e2e) running with ASPNETCORE_ENVIRONMENT=E2E. ` +
      `Run: docker exec reeve-e2e-backend env | grep ASPNETCORE_ENVIRONMENT. ` +
      `See docs/development/e2e-testing.md for the stack.`,
    )
  }

  const backendBaseUrl = process.env.E2E_API_BASE_URL_FOR_BACKEND ?? 'http://backend:8080'
  const url = `${backendBaseUrl}/api/test/webhooks/receive`

  async function poll(sinceId = cursor): Promise<TPayload[]> {
    const response = await api.get(`/api/test/webhooks/received?since=${sinceId}`)
    if (!response.ok()) {
      throw new Error(`poll /api/test/webhooks/received returned ${response.status()}`)
    }
    const body = await response.json() as { count: number; items: Array<{ id: number; body: string }> }
    const newItems = body.items.map(item => {
      try {
        return JSON.parse(item.body) as TPayload
      } catch {
        return {} as TPayload
      }
    })
    received.push(...newItems)
    if (body.items.length > 0) {
      cursor = Math.max(cursor, ...body.items.map(i => i.id))
    }
    return newItems
  }

  async function clear(): Promise<void> {
    await api.delete('/api/test/webhooks/received')
    received.length = 0
    cursor = 0
  }

  return {
    url,
    received,
    poll,
    clear,
    close: () => Promise.resolve(),
  }
}

export async function setTestClock(api: APIRequestContext, nowUtc: string) {
  await expect(
    await api.post('/api/test/clock', {
      data: { nowUtc },
    }),
    `set test clock to ${nowUtc}`,
  ).toBeOK()
}

function defaultState(deviceType: string) {
  switch (deviceType.toLowerCase()) {
    case 'light':
      return { on: false, brightness: 50 }
    case 'sensor':
      return { motion: false, battery: 100 }
    case 'cover':
      return { state: 'OPEN', position: 100 }
    case 'switch':
      return { on: false }
    default:
      return {}
  }
}

export function defaultEmailNotificationConfig() {
  return {
    SmtpHost: process.env.E2E_SMTP_HOST_FOR_BACKEND ?? 'mailhog',
    SmtpPort: process.env.E2E_SMTP_PORT_FOR_BACKEND ?? '1025',
    SmtpFrom: 'test@reeve.local',
    SmtpTo: 'user@example.com',
    SmtpSecurity: 'None',
  }
}

export async function ensureNotificationsPlugin(
  api: APIRequestContext,
  config: Record<string, string> = defaultEmailNotificationConfig(),
  displayName = 'E2E Notifications',
) {
  // SmtpSecurity is required. A create fills the declared default, an update checks the config as sent.
  config = { SmtpSecurity: 'Auto', ...config }
  const instances = await json<Array<{ id: string; pluginTypeId: string; displayName: string }>>(
    await api.get('/api/plugins/instances'),
    'get plugin instances',
  )
  const existing = instances.find((instance) => instance.pluginTypeId === 'notifications' && instance.displayName === displayName)

  if (existing) {
    await expect(
      await api.put(`/api/plugins/instances/${existing.id}`, {
        data: { displayName, isEnabled: true, config },
      }),
      'update notifications plugin',
    ).toBeOK()
    return existing.id
  }

  const type = (
    await json<Array<{
      pluginTypeId: string
      requestedPermissions?: Array<{ code: string }>
      requestedDeviceTypes?: string[]
      requestedHosts?: string[]
    }>>(await api.get('/api/plugins/types'), 'get plugin types')
  ).find((candidate) => candidate.pluginTypeId === 'notifications')
  expect(type, 'the notifications plugin type must be loaded — check deploy/e2e/fetch-device-source.sh').toBeDefined()

  const created = await json<{ id: string }>(
    await api.post('/api/plugins/instances', {
      data: {
        pluginTypeId: 'notifications',
        displayName,
        isEnabled: true,
        config,
        grant: {
          grantedCodes: (type!.requestedPermissions ?? []).map((permission) => permission.code),
          grantedDeviceTypes: type!.requestedDeviceTypes ?? [],
          grantedHosts: type!.requestedHosts ?? [],
        },
      },
    }),
    'create notifications plugin',
  )
  return created.id
}

export interface SeedPermissionedRepoBody {
  slug: string
  displayName?: string
  pluginTypeId?: string
  version?: string
  permissions?: string[]
  deviceTypes?: string[]
  deployment?: DeploymentManifestSeed
}

export interface DeploymentSeedImage {
  ref: string
  digest: string
  platforms?: string[]
}

export interface DeploymentSeedPort {
  name: string
  port: number
  protocol: 'tcp' | 'udp' | 'TCP' | 'UDP'
}

export interface DeploymentSeedAttachmentSlot {
  parameter: string
  description?: string
}

export interface DeploymentSeedNetwork {
  hostNetwork?: boolean
  mdns?: boolean
  ipv6Required?: boolean
  ports?: DeploymentSeedPort[]
  attachments?: DeploymentSeedAttachmentSlot[]
}

export interface DeploymentSeedVolume {
  id: string
  mountPath: string
  size: string
  criticality: 'cache' | 'recoverable' | 'critical'
  description?: string
  accessMode?: 'rwo'
}

export type DeploymentSeedParameterType =
  | 'text'
  | 'integer'
  | 'boolean'
  | 'password'
  | 'enum'
  | 'devicePath'
  | 'nodeSelector'
  | 'networkInterface'
  | 'storageSize'
  | 'storageClass'
  | 'hostPath'
  | 'networkAttachment'

export interface DeploymentSeedParameter {
  name: string
  type: DeploymentSeedParameterType
  displayName?: string
  description?: string
  required?: boolean
  default?: string | number | boolean | null
  enumValues?: string[]
  hint?: string
}

export interface DeploymentSeedPrivileges {
  capabilities?: Array<'NET_ADMIN' | 'NET_RAW' | 'SYS_ADMIN' | 'NET_BIND_SERVICE' | 'SETUID' | 'SETGID'>
  privileged?: boolean
  runAsRoot?: boolean
  hostDbus?: boolean
  tunDevice?: boolean
  callsBackendRest?: boolean
}

export interface DeploymentSeedHealth {
  mode: string
  heartbeatSeconds?: number
  http?: { port: number; livenessPath?: string; readinessPath?: string }
}

export interface DeploymentSeedExtensions {
  reeve: { protocol: { version: string; minSupported: string }; apiSchema?: string }
}

export interface DeploymentSeedWorkload {
  id: string
  displayName: string
  image: DeploymentSeedImage
  kind: 'service' | 'single-node' | 'per-node' | 'scan-per-node'
  network?: DeploymentSeedNetwork
  privileges?: DeploymentSeedPrivileges
  volumes?: DeploymentSeedVolume[]
  health: DeploymentSeedHealth
  extensions: DeploymentSeedExtensions
  parameters?: DeploymentSeedParameter[]
}

export interface DeploymentManifestSeed {
  schemaVersion: 1
  workloads: DeploymentSeedWorkload[]
}

export async function seedPermissionedRepository(api: APIRequestContext, body: SeedPermissionedRepoBody) {
  return json<{ repositoryId: string; releaseId: string; pluginTypeId: string }>(
    await api.post('/api/test/plugins/marketplace/seed-repository', { data: body }),
    `seed permissioned repo ${body.slug}`,
  )
}

export interface DeploymentBearingRelease {
  repositoryId: string
  releaseId: string
  pluginTypeId: string
  version: string
}

export async function seedDeploymentBearingRelease(
  api: APIRequestContext,
  body: SeedPermissionedRepoBody & { deployment: DeploymentManifestSeed },
): Promise<DeploymentBearingRelease> {
  const seeded = await seedPermissionedRepository(api, body)
  const version = body.version ?? '1.0.0'

  const releases = await json<Array<{ version: string; manifestJson: string | null; isYanked?: boolean }>>(
    await api.get(`/api/plugins/repositories/${seeded.repositoryId}/releases`),
    `list releases of seeded repository ${body.slug}`,
  )

  const match = releases.find((release) => release.version === version && release.isYanked !== true)
  if (!match) {
    throw new Error(
      `seedDeploymentBearingRelease(${body.slug}): the seed returned repository ${seeded.repositoryId} but no ` +
      `non-yanked release ${version} came back from GET /api/plugins/repositories/${seeded.repositoryId}/releases ` +
      `(saw: ${releases.map((r) => `${r.version}${r.isYanked ? ' [yanked]' : ''}`).join(', ') || '<none>'}).`,
    )
  }

  let parsed: unknown = null
  if (match.manifestJson) {
    try {
      parsed = JSON.parse(match.manifestJson)
    } catch {
      parsed = null
    }
  }
  const deployment =
    parsed && typeof parsed === 'object' ? (parsed as { deployment?: unknown }).deployment : undefined

  if (!deployment || typeof deployment !== 'object') {
    throw new Error(
      `seedDeploymentBearingRelease(${body.slug}): release ${version} came back WITHOUT a manifest ` +
      `\`deployment\` section, so PluginInstallDialog would render the single-stage form and the install ` +
      `WIZARD would never appear. Either the backend seed endpoint is not threading the \`deployment\` field ` +
      `(TestController.BuildMarketplaceManifest) or the stack is not the E2E image running with ` +
      `ASPNETCORE_ENVIRONMENT=E2E. Manifest was: ${match.manifestJson ?? '<null>'}`,
    )
  }

  return {
    repositoryId: seeded.repositoryId,
    releaseId: seeded.releaseId,
    pluginTypeId: seeded.pluginTypeId,
    version,
  }
}

export async function pinWorkloadProvider(
  api: APIRequestContext,
  provider: 'kubernetes' | 'docker' | 'manual',
  options: { externalGatewayUrl?: string } = {},
) {
  if (provider === 'manual') {
    await saveWorkloadProviderEntry(api, 'manual', {}, 'create the manual provider entry')
  }
  const pinned = (await saveWorkloadSelection(
    api,
    { provider },
    `pin workload orchestration provider to ${provider}`,
  )) as { effectiveProvider: string }
  if (provider === 'manual') {
    await setWorkloadGatewayUrls(
      api,
      { manualExternalGatewayUrl: options.externalGatewayUrl ?? 'https://reeve-e2e.example.com' },
      'pin the manual external gateway URL',
    )
  }
  return pinned
}
