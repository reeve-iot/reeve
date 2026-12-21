import { randomUUID } from 'node:crypto'
import { expect, request as playwrightRequest, test, type APIRequestContext, type APIResponse } from '@playwright/test'
import { ADMIN_PASSWORD, ADMIN_USERNAME, API_BASE_URL, KUBERNETES_STACK, VIRTUAL_DEVICES_BASE_URL } from './env'
import { isBootstrapAdmin, rememberAdminPassword, resetRememberedAdminPassword, resolveLoginCandidates, resolveNextBootstrapPassword } from './bootstrap-credentials'

export type JsonObject = Record<string, unknown>

export async function newApiContext(baseRequest?: { newContext: (options: Record<string, unknown>) => Promise<APIRequestContext> }) {
  const factory = (baseRequest && typeof baseRequest.newContext === 'function') ? baseRequest : playwrightRequest
  const context = await factory.newContext({
    baseURL: API_BASE_URL,
    ignoreHTTPSErrors: true,
    extraHTTPHeaders: { 'content-type': 'application/json' },
  })
  await login(context, ADMIN_USERNAME, ADMIN_PASSWORD)
  return context
}

export async function newVirtualDevicesContext(baseRequest?: { newContext: (options: Record<string, unknown>) => Promise<APIRequestContext> }) {
  const factory = (baseRequest && typeof baseRequest.newContext === 'function') ? baseRequest : playwrightRequest
  return factory.newContext({
    baseURL: VIRTUAL_DEVICES_BASE_URL,
    ignoreHTTPSErrors: true,
    extraHTTPHeaders: { 'content-type': 'application/json' },
  })
}

type LoginCandidateOutcome = { done: true; value: unknown } | { done: false }

async function tryLoginCandidate(
  api: APIRequestContext,
  userName: string,
  password: string | undefined,
  candidate: string,
  depth: number,
): Promise<LoginCandidateOutcome> {
  console.log(`trying candidate password: ${candidate.substring(0, 3)}...`)
  const response = await api.post('/api/auth/login', { data: { userName, password: candidate } })
  console.log(`login response status: ${response.status()}`)
  if (response.status() === 401) {
    return { done: false }
  }

  if (response.status() === 423 && isBootstrapAdmin(userName)) {
    await resetDatabase(api, { reauthenticate: false })
    return { done: true, value: await login(api, userName, password, depth + 1) }
  }

  await expect(response, `login as ${userName}`).toBeOK()
  const body = (await response.json()) as { requiresPasswordChange: boolean; user?: unknown }

  if (body.requiresPasswordChange) {
    if (!isBootstrapAdmin(userName)) {
      throw new Error(`User ${userName} requires a password change but no interactive bootstrap flow is available in E2E helper.`)
    }

    const nextPassword = resolveNextBootstrapPassword(candidate)
    const changeResponse = await api.post('/api/auth/change-bootstrap-password', {
      data: { currentPassword: candidate, newPassword: nextPassword },
    })
    await expect(changeResponse, 'change bootstrap password').toBeOK()
    rememberAdminPassword(nextPassword)

    if (await hasAuthenticatedSession(api)) {
      return { done: true, value: await changeResponse.json() }
    }

    return { done: false }
  }

  if (isBootstrapAdmin(userName)) {
    rememberAdminPassword(candidate)
  }

  if (await hasAuthenticatedSession(api)) {
    return { done: true, value: body.user }
  }
  return { done: false }
}

export async function login(api: APIRequestContext, userName: string, password?: string, depth = 0) {
  if (depth > 3) {
    throw new Error(`Login recursion limit reached for ${userName}`)
  }
  const passwordCandidates = resolveLoginCandidates(userName, password)
  if (passwordCandidates.length === 0) {
    throw new Error('E2E_ADMIN_PASSWORD is required for authenticated E2E tests.')
  }

  for (let attempt = 0; attempt < 4; attempt += 1) {
    console.log(`login attempt ${attempt + 1} for ${userName}`)
    for (const candidate of passwordCandidates) {
      const outcome = await tryLoginCandidate(api, userName, password, candidate, depth)
      if (outcome.done) return outcome.value
    }

    await new Promise((resolve) => setTimeout(resolve, 300))
  }

  throw new Error(`Unable to authenticate as ${userName} with available credential candidates.`)
}

export async function expectStatus(response: APIResponse, status: number, label: string) {
  expect(response.status(), `${label}: ${await response.text().catch(() => '')}`).toBe(status)
}

export async function requirePluginType(api: APIRequestContext, pluginTypeId: string): Promise<void> {
  const types = await json<Array<{ pluginTypeId: string }>>(
    await api.get('/api/plugins/types'),
    `list plugin types before requiring '${pluginTypeId}'`,
  )
  const available = types.map((type) => type.pluginTypeId)
  test.skip(
    !available.includes(pluginTypeId),
    `compose-e2e hosts no plugin type '${pluginTypeId}' (it provisions only [${available.join(', ')}]) — ` +
      'it was extracted to reeve-common-plugins and nothing installs it here. See deploy/e2e/README.md.',
  )
}

export async function json<T = JsonObject>(response: APIResponse, label: string): Promise<T> {
  await expect(response, label).toBeOK()
  return response.json() as Promise<T>
}

export async function installRelease(
  api: APIRequestContext,
  repositoryId: string,
  body: Record<string, unknown>,
  what: string,
) {
  const url = `/api/plugins/repositories/${repositoryId}/install`
  const first = await api.post(url, { data: body })
  if (first.ok()) {
    return
  }

  const problem = (await first.json().catch(() => null)) as
    | { reason?: string; anomalies?: Array<{ code: string }> }
    | null
  const anomalies = problem?.anomalies?.map((anomaly) => anomaly.code) ?? []
  expect(
    problem?.reason === 'requires_confirmation' && anomalies.length > 0,
    `install ${what}: ${await first.text().catch(() => first.status())}`,
  ).toBe(true)

  await expect(
    await api.post(url, { data: { ...body, acknowledgedAnomalies: anomalies } }),
    `install ${what} (acknowledging ${anomalies.join(', ')})`,
  ).toBeOK()
}

export type WorkloadProviderId = 'kubernetes' | 'docker' | 'manual'

const WORKLOAD_SETTINGS_ROUTE = '/api/integrations/workload-orchestrator'

export async function saveWorkloadProviderEntry(
  api: APIRequestContext,
  provider: WorkloadProviderId,
  entry: JsonObject,
  label: string,
): Promise<JsonObject> {
  return json(await api.put(`${WORKLOAD_SETTINGS_ROUTE}/providers/${provider}`, { data: entry }), label)
}

export async function saveWorkloadSelection(
  api: APIRequestContext,
  selection: JsonObject,
  label: string,
): Promise<JsonObject> {
  return json(await api.put(`${WORKLOAD_SETTINGS_ROUTE}/selection`, { data: selection }), label)
}

export async function setWorkloadGatewayUrls(
  api: APIRequestContext,
  urls: {
    dockerGatewayUrl?: string | null
    kubernetesGatewayUrl?: string | null
    manualExternalGatewayUrl?: string | null
  },
  label: string,
): Promise<JsonObject> {
  const current = await json<{ workloadProviders: { providers: Record<string, JsonObject | null | undefined> } }>(
    await api.get(WORKLOAD_SETTINGS_ROUTE),
    `${label}: read the provider entries`,
  )
  const keyed = [
    ['docker', 'gatewayUrl', urls.dockerGatewayUrl],
    ['kubernetes', 'gatewayUrl', urls.kubernetesGatewayUrl],
    ['manual', 'externalGatewayUrl', urls.manualExternalGatewayUrl],
  ] as const
  let last: JsonObject = {}
  for (const [provider, key, value] of keyed) {
    if (value === undefined) {
      continue
    }
    last = await saveWorkloadProviderEntry(
      api,
      provider,
      { ...current.workloadProviders.providers[provider], [key]: value },
      `${label} (${provider})`,
    )
  }
  return last
}

export class FatalWaitError extends Error {}

export async function waitFor<T>(
  description: string,
  action: () => Promise<T | undefined | null | false>,
  timeoutMs = 20_000,
  intervalMs = 500,
): Promise<T> {
  const deadline = Date.now() + timeoutMs
  let lastError: unknown

  while (Date.now() < deadline) {
    try {
      const result = await action()
      if (result) {
        return result
      }
    } catch (error) {
      if (error instanceof FatalWaitError) {
        throw error
      }
      lastError = error
    }

    await new Promise((resolve) => setTimeout(resolve, intervalMs))
  }

  const reason = lastError === undefined ? '' : `: ${lastError instanceof Error ? lastError.message : JSON.stringify(lastError)}`
  throw new Error(`Timed out waiting for ${description}${reason}`)
}

async function hasAuthenticatedSession(api: APIRequestContext) {
  const response = await api.get('/api/auth/me')
  console.log(`hasAuthenticatedSession: /api/auth/me returned ${response.status()}`)
  if (response.status() !== 200) {
    console.log(`hasAuthenticatedSession: response body: ${await response.text().catch(() => 'N/A')}`)
  }
  return response.status() === 200
}

export async function resetDatabase(
  api: APIRequestContext,
  options: { reauthenticate?: boolean; skipAdminOnboarding?: boolean; scope?: 'domain' | 'all' } = {},
) {
  const response = await api.post(`/api/test/reset${options.scope === 'all' ? '?scope=all' : ''}`, { data: {} })
  await expect(response, 'reset database').toBeOK()
  if (!KUBERNETES_STACK) {
    await seedDefaultPool(api)
  }
  resetRememberedAdminPassword()

  if (options.reauthenticate ?? true) {
    await login(api, ADMIN_USERNAME, ADMIN_PASSWORD)
    if (options.skipAdminOnboarding ?? true) {
      const skipResponse = await api.post('/api/users/me/onboarding/skip', { data: {} })
      await expect(skipResponse, 'skip admin onboarding').toBeOK()
    }
  }

  return response
}

export async function seedDefaultPool(api: APIRequestContext) {
  const response = await api.post('/api/test/plugins/pools/default', { data: {} })
  await expect(response, 'seed the default pool').toBeOK()
  return response
}

export async function createRole(api: APIRequestContext, name: string, permissionCodes: string[]) {
  return json<{ id: string; name: string; permissionCodes: string[] }>(
    await api.post('/api/admin/roles', {
      data: { name, description: `E2E role ${name}`, permissionCodes },
    }),
    `create role ${name}`,
  )
}

export async function createUser(api: APIRequestContext, userName: string, displayName: string, password: string, roleIds: string[]) {
  return json<{ id: string; userName: string; displayName: string; roleIds: string[] }>(
    await api.post('/api/admin/users', {
      data: {
        userName,
        displayName,
        email: `${userName}@e2e.local`,
        status: 'Active',
        password,
        roleIds,
      },
    }),
    `create user ${userName}`,
  )
}

export async function getDevices(api: APIRequestContext) {
  return json<Array<{ id: string; friendlyName: string; deviceType: string; sourceId: string }>>(
    await api.get('/api/devices'),
    'get devices',
  )
}

export async function getDevice(api: APIRequestContext, deviceId: string) {
  return json<{ id: string; friendlyName: string; deviceType: string; state: JsonObject }>(
    await api.get(`/api/devices/${deviceId}`),
    `get device ${deviceId}`,
  )
}

export async function updateDeviceState(api: APIRequestContext, deviceId: string, capabilityKey: string, value: unknown) {
  return json<{ success: boolean }>(
    await api.put(`/api/devices/${deviceId}/state`, {
      data: { capabilityKey, value },
    }),
    `update device ${deviceId} state`,
  )
}

export async function createScene(
  api: APIRequestContext,
  name: string,
  description: string,
  actions: Array<{ deviceId: string; capabilityKey: string; targetValueJson: string }>,
) {
  return json<{ id: string; name: string }>(
    await api.post('/api/scenes', {
      data: {
        name,
        description,
        icon: null,
        color: null,
        isEnabled: true,
        actions,
      },
    }),
    `create scene ${name}`,
  )
}

export async function createAutomation(
  api: APIRequestContext,
  name: string,
  description: string,
  workflowId: string,
  triggers: Array<{ triggerTypeId: string; configurationJson: string }>,
) {
  return json<{ id: string; name: string }>(
    await api.post('/api/automations', {
      data: {
        name,
        description,
        workflowId,
        inputParametersJson: null,
        triggers,
      },
    }),
    `create automation ${name}`,
  )
}

export async function executeAutomation(api: APIRequestContext, automationId: string) {
  const automation = await json<{ id: string; workflowId: string }>(
    await api.get(`/api/automations/${automationId}`),
    `get automation ${automationId}`,
  )
  const response = await api.post(`/api/workflows/${automation.workflowId}/execute`, { data: {} })
  await expect(response, `execute workflow ${automation.workflowId} for automation ${automationId}`).toBeOK()
  return response
}

export async function getAutomationLogs(api: APIRequestContext, automationId: string) {
  const paged = await json<{ items: Array<{ id: string; status: string; startedAtUtc: string }> }>(
    await api.get(`/api/automations/${automationId}/executions`),
    `get automation executions for ${automationId}`,
  )
  return paged.items
}

export interface WorkflowSaveAnswer {
  workflow: { id: string; name: string }
  outcome: string
  versionPublished: boolean
  diagnostics: CompilationDiagnostic[]
}

export interface CompilationDiagnostic {
  ruleId: string
  message: string
  nodeId: string | null
  portName: string | null
  canvasPath: Array<{ nodeId: string; branchName: string }>
  blockSource: string | null
}

function describeDiagnostic(diagnostic: CompilationDiagnostic): string {
  const canvas = diagnostic.canvasPath.map((segment) => `${segment.nodeId}/${segment.branchName}`).join(' > ') || 'root'
  const at = [`canvas ${canvas}`]
  if (diagnostic.nodeId !== null) at.push(`node '${diagnostic.nodeId}'`)
  if (diagnostic.portName !== null) at.push(`port '${diagnostic.portName}'`)
  if (diagnostic.blockSource !== null) at.push(`block source '${diagnostic.blockSource}'`)
  return `[${diagnostic.ruleId}] ${diagnostic.message} (${at.join(', ')})`
}

export async function createdWorkflow(response: APIResponse, label: string) {
  const answer = await json<WorkflowSaveAnswer>(response, label)
  if (!answer.versionPublished) {
    const reasons = answer.diagnostics.map((diagnostic) => `\n  ${describeDiagnostic(diagnostic)}`).join('')
    throw new Error(
      `${label}: the host stored a draft (outcome '${answer.outcome}'), so it will not run; ` +
        `${answer.diagnostics.length} diagnostic(s):${reasons}`,
    )
  }
  return answer.workflow
}

export async function createExecutableWorkflow(api: APIRequestContext, name: string) {
  const definition = {
    nodes: [
      {
        id: 'add',
        blockTypeId: 'Math',
        position: { x: 100, y: 100 },
        configuration: { A: 1, B: 2, Op: 'Add' },
      },
    ],
    edges: [],
  }

  return createdWorkflow(
    await api.post('/api/workflows', {
      data: {
        name,
        description: 'Executable workflow seeded for Playwright UI automation tests',
        definitionJson: JSON.stringify(normalizeWorkflowDefinition(definition)),
        inputParametersJson: null,
        outputParametersJson: null,
      },
    }),
    `create executable workflow ${name}`,
  )
}

export function normalizeWorkflowDefinition<T extends JsonObject>(definition: T): T {
  const WORKFLOW_INPUT_ID = '__workflow_input__'
  const nodes = Array.isArray(definition.nodes) ? [...(definition.nodes as JsonObject[])] : []
  const edges = [...((definition.edges as JsonObject[] | undefined) ?? [])]
  if (nodes.length === 0) return { ...definition, edges }

  const normalizedNodes = nodes.map((node) => {
    const subCanvases = node.subCanvases as Record<string, JsonObject> | undefined
    if (!subCanvases) return node
    return {
      ...node,
      subCanvases: Object.fromEntries(
        Object.entries(subCanvases).map(([name, canvas]) => [name, normalizeWorkflowDefinition(canvas)]),
      ),
    }
  })

  const ids = new Set(normalizedNodes.map((n) => n.id as string))
  const hasIncoming = new Set(
    edges
      .filter((c) => ids.has(c.sourceNodeId as string))
      .map((c) => c.targetNodeId as string),
  )

  const inputNode = normalizedNodes.find((n) => n.blockTypeId === 'WorkflowInput')
  const inputId = (inputNode?.id as string) ?? WORKFLOW_INPUT_ID
  const withInput = inputNode
    ? normalizedNodes
    : [{ id: inputId, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} }, ...normalizedNodes]

  const startEdges = withInput
    .filter((n) => n.id !== inputId && !hasIncoming.has(n.id as string))
    .map((n) => ({
      id: `e_${inputId}_${n.id as string}`,
      sourceNodeId: inputId,
      targetNodeId: n.id as string,
      mappings: {},
    }))

  return { ...definition, nodes: withInput, edges: [...edges, ...startEdges] }
}

export async function createWorkflow(api: APIRequestContext, name: string, description: string, definition: JsonObject) {
  return createdWorkflow(
    await api.post('/api/workflows', {
      data: {
        name,
        description,
        definitionJson: JSON.stringify(normalizeWorkflowDefinition(definition)),
        inputParametersJson: null,
        outputParametersJson: null,
      },
    }),
    `create workflow ${name}`,
  )
}

export type PropertyArgument = 'Boolean' | 'Number' | 'String' | 'Collection<String>'

export function setPropertyNode(id: string, position: { x: number; y: number }, argument: PropertyArgument) {
  return { id, blockTypeId: 'SetProperty', position, configuration: {}, typeArguments: { T: argument } }
}

export function setPropertyLiterals(deviceId: string, key: string, value: boolean | number | string | string[]) {
  return {
    Target: { type: 'literal', literalValue: { deviceId, key } },
    Value: { type: 'literal', literalValue: value },
  }
}

export function presenceLightOnWorkflow(lightDeviceId: string) {
  const start = '__workflow_input__'
  return {
    nodes: [
      { id: start, blockTypeId: 'WorkflowInput', position: { x: 0, y: 0 }, configuration: {} },
      setPropertyNode('turn-light-on', { x: 160, y: 120 }, 'Boolean'),
      setPropertyNode('set-light-brightness', { x: 160, y: 260 }, 'Number'),
    ],
    edges: [
      {
        id: `e_${start}_turn-light-on`, sourceNodeId: start, targetNodeId: 'turn-light-on',
        mappings: setPropertyLiterals(lightDeviceId, 'light.isOn', true),
      },
      {
        id: `e_${start}_set-light-brightness`, sourceNodeId: start, targetNodeId: 'set-light-brightness',
        mappings: setPropertyLiterals(lightDeviceId, 'light.brightness', 85),
      },
    ],
  }
}

export async function createSharedDashboard(api: APIRequestContext, name: string, deviceId: string, friendlyName: string) {
  return json<{ id: string; name: string }>(
    await api.post('/api/dashboards/shared', {
      data: { name, definitionJson: JSON.stringify(dashboardDefinition(deviceId, friendlyName)) },
    }),
    `create shared dashboard ${name}`,
  )
}

export function dashboardDefinition(deviceId: string, friendlyName: string) {
  return {
    version: 1,
    rootContainer: {
      id: randomUUID(),
      layout: 'columns',
      sizes: [50, 50],
      children: [
        {
          id: randomUUID(),
          layout: 'rows',
          sizes: [50, 50],
          children: [
            {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'device', label: null, deviceId, hiddenCapabilities: [] },
                { id: randomUUID(), type: 'text', label: 'E2E Text', content: `Device: ${friendlyName}`, fontSize: 'medium', fontStyle: 'normal' },
                { id: randomUUID(), type: 'clock', label: 'E2E Clock', format: 'digital', timezone: null },
                { id: randomUUID(), type: 'statCard', label: 'E2E Stat', title: 'Light state', value: 'ON', subtitle: friendlyName },
              ],
            },
            {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [
                { id: randomUUID(), type: 'image', label: 'E2E Image', url: 'https://example.com/image.png' },
                { id: randomUUID(), type: 'link', label: 'E2E Link', href: 'https://example.com', external: true },
              ],
            },
          ],
          widgets: [],
        },
        {
          id: randomUUID(),
          layout: 'leaf',
          sizes: [],
          children: [],
          widgets: [
            {
              id: randomUUID(),
              type: 'historicalChart',
              label: 'E2E History',
              timeRangeHours: 24,
              series: [{ id: randomUUID(), deviceId, metricName: 'brightness', color: '#165dff' }],
            },
            {
              id: randomUUID(),
              type: 'statisticsTable',
              label: 'E2E Stats Table',
              timeRangeHours: 24,
              series: [{ id: randomUUID(), deviceId, metricName: 'brightness', color: '#16a34a' }],
              metrics: ['min', 'max', 'avg', 'count', 'last'],
            },
          ],
        },
      ],
      widgets: [],
    },
  }
}
