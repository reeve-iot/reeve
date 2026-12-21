import { expect, type APIRequestContext } from '@playwright/test'
import { KUBERNETES_STACK, VIRTUAL_DEVICES_BASE_URL } from './env'
import { json, saveWorkloadProviderEntry, saveWorkloadSelection, waitFor } from './api'
import { exposeSimulator } from './kubernetes'
import { ensureKubernetesSubstrate } from './pools'

export async function resetVirtualDevices(virtualApi: APIRequestContext) {
  await waitFor(`reset the simulator on ${VIRTUAL_DEVICES_BASE_URL}`, async () => {
    const response = await virtualApi.post('/api/reset')
    return response.ok()
  }, 120_000, 1_000)
}

export async function createVirtualLight(virtualApi: APIRequestContext, sourceId: string, friendlyName: string) {
  return createVirtualDevice(virtualApi, sourceId, friendlyName, 'Light', { on: false, brightness: 50 })
}

export async function createVirtualDevice(
  virtualApi: APIRequestContext,
  sourceId: string,
  friendlyName: string,
  deviceType: string,
  state: Record<string, unknown>,
) {
  return json(
    await virtualApi.post('/api/devices', {
      data: {
        sourceId,
        friendlyName,
        deviceType,
        online: true,
        state,
      },
    }),
    `create virtual ${deviceType} ${sourceId}`,
  )
}

export async function patchVirtualState(virtualApi: APIRequestContext, sourceId: string, state: Record<string, unknown>) {
  await expect(await virtualApi.patch(`/api/devices/${sourceId}/state`, { data: { state } }), `patch virtual ${sourceId}`).toBeOK()
}

const SIMULATOR_HOST_PORT = Number(new URL(VIRTUAL_DEVICES_BASE_URL).port || '5179')

const RECYCLE_GRACE_MS = 45_000

// Every spec resets the database, which restarts the plugin instance, and each start closes the simulator's
// gateway session for a fresh snapshot. The session client resets its reconnect backoff only after a session that
// served for 30 s, so between specs the simulator can wait up to 30 s before it reconnects. Waits that depend on that
// session have to outlast the cap.
const SESSION_RECONNECT_WAIT_MS = 45_000

export async function ensureVirtualDevicesPlugin(
  api: APIRequestContext,
  options: { portWaitMs?: number; awaitFreshSession?: boolean } = {},
) {
  if (KUBERNETES_STACK) {
    await ensureKubernetesSubstrate(api)
  }
  await ensureDeviceSourceInstalled(api)

  const types = await json<Array<{ pluginTypeId: string }>>(await api.get('/api/plugins/types'), 'get plugin types')
  expect(types.map((type) => type.pluginTypeId), 'loaded plugin types').toContain('virtual-devices')

  const instances = await json<Array<{ id: string; pluginTypeId: string; displayName: string; isEnabled: boolean }>>(
    await api.get('/api/plugins/instances'),
    'get plugin instances',
  )
  const existing = instances.find((instance) => instance.pluginTypeId === 'virtual-devices')

  const startsOnEnable = !existing?.isEnabled
  const sessionsBeforeStart = startsOnEnable && options.awaitFreshSession ? await readSimulatorSessionIds(api) : new Set<string>()

  const instanceId = existing
    ? existing.id
    : (
        await json<{ id: string }>(
          await api.post('/api/plugins/instances', {
            data: { pluginTypeId: 'virtual-devices', displayName: 'E2E Virtual Devices', isEnabled: true, config: {} },
          }),
          'create virtual devices plugin',
        )
      ).id

  await expect(
    await api.put(`/api/plugins/instances/${instanceId}/enabled`, { data: { isEnabled: true } }),
    'enable the virtual devices plugin instance',
  ).toBeOK()

  await publishSimulatorPort(api, options.portWaitMs)
  if (startsOnEnable && options.awaitFreshSession) {
    await waitForSimulatorSessionAfterStart(api, sessionsBeforeStart)
  }
  return instanceId
}

async function readSimulatorSessionIds(api: APIRequestContext) {
  const workloads = await json<{ instances: Array<{ id: string; workloadId: string }> }>(
    await api.get('/api/workloads'),
    'get workloads',
  )
  const simulator = workloads.instances.find((instance) => instance.workloadId === 'simulator')
  if (!simulator) {
    return new Set<string>()
  }

  const status = await json<{ liveSessions: Array<{ instanceId: string; sessionId: string }> }>(
    await api.get('/api/integrations/workload-orchestrator/gateway-status'),
    'get the workload gateway status',
  )
  return new Set(
    status.liveSessions
      .filter((session) => session.instanceId === simulator.id)
      .map((session) => session.sessionId),
  )
}

async function waitForSimulatorSessionAfterStart(api: APIRequestContext, sessionsBeforeStart: ReadonlySet<string>) {
  await waitFor('a simulator gateway session that connected after the plugin instance started', async () => {
    const current = await readSimulatorSessionIds(api)
    return [...current].some((sessionId) => !sessionsBeforeStart.has(sessionId))
  }, SESSION_RECONNECT_WAIT_MS)
}

async function ensureDeviceSourceInstalled(api: APIRequestContext) {
  const [workloadsResponse, typesResponse] = await Promise.all([
    api.get('/api/workloads'),
    api.get('/api/plugins/types'),
  ])

  for (const [what, response] of [['workloads', workloadsResponse], ['plugin types', typesResponse]] as const) {
    if (response.status() === 401 || response.status() === 403) {
      throw new Error(
        `Cannot arrange the device source: GET ${what} returned ${response.status()}. This context has no `
        + 'admin session — arrange it with an authenticated one rather than treating the source as absent.',
      )
    }
  }

  const deployed = workloadsResponse.ok()
    && ((await workloadsResponse.json()) as { instances?: Array<{ workloadId: string }> })
      .instances?.some((instance) => instance.workloadId === 'simulator') === true

  const typeLoaded = typesResponse.ok()
    && ((await typesResponse.json()) as Array<{ pluginTypeId: string }>)
      .some((type) => type.pluginTypeId === 'virtual-devices')

  if (deployed && typeLoaded) {
    return
  }

  if (!KUBERNETES_STACK) {
    await configureDockerProvider(api)
  }
  await purgeOrphanedSimulators(api)

  const reference = process.env.E2E_PLUGIN_OCI_REFERENCE
    ?? 'host.docker.internal:5010/reeve-iot/reeve-plugin-virtual-devices'

  const repositories = await json<Array<{ id: string; slug: string }>>(
    await api.get('/api/plugins/repositories'),
    'list plugin repositories',
  )
  let repository = repositories.find((repo) => repo.slug === reference)

  repository ??= await json<{ id: string; slug: string }>(
    await api.post('/api/plugins/repositories', {
      data: { slug: reference, displayName: 'Virtual Devices (local mirror)', provider: 'Oci' },
    }),
    'add the virtual-devices OCI repository',
  )

  await expect(
    await api.post(`/api/plugins/repositories/${repository.id}/sync`),
    'sync the virtual-devices repository',
  ).toBeOK()

  const releases = await json<Array<{ version: string }>>(
    await api.get(`/api/plugins/repositories/${repository.id}/releases`),
    'list virtual-devices releases',
  )
  expect(releases.length, 'virtual-devices releases in the mirror').toBeGreaterThan(0)

  const instances = await json<Array<{ id: string; pluginTypeId: string }>>(
    await api.get('/api/plugins/instances'),
    'get plugin instances',
  )
  const existing = instances.find((instance) => instance.pluginTypeId === 'virtual-devices')

  const installBody = {
    version: releases[0].version,
    displayName: 'E2E Virtual Devices',
    isEnabled: true,
    grantedPermissions: ['workloads.deploy', 'workloads.command'],
    workloadConsentAcknowledged: true,
    ...(existing ? { instanceId: existing.id } : {}),
  }

  const first = await api.post(`/api/plugins/repositories/${repository.id}/install`, { data: installBody })
  if (first.ok()) {
    return
  }

  const problem = (await first.json().catch(() => null)) as
    | { reason?: string; anomalies?: Array<{ code: string }> }
    | null
  const anomalies = problem?.anomalies?.map((anomaly) => anomaly.code) ?? []
  expect(
    problem?.reason === 'requires_confirmation' && anomalies.length > 0,
    `install the virtual-devices plugin: ${await first.text().catch(() => first.status())}`,
  ).toBe(true)

  await expect(
    await api.post(`/api/plugins/repositories/${repository.id}/install`, {
      data: { ...installBody, acknowledgedAnomalies: anomalies },
    }),
    `install the virtual-devices plugin (acknowledging ${anomalies.join(', ')})`,
  ).toBeOK()
}

export async function configureDockerProvider(api: APIRequestContext) {
  await saveWorkloadProviderEntry(
    api,
    'docker',
    {
      socketUri: 'unix:///var/run/docker.sock',
      networkName: process.env.E2E_COMPOSE_NETWORK ?? 'reeve-e2e_default',
      volumeNamePrefix: 'reeve-e2e-wl',
      registryCredentials: [],
      gatewayUrl: process.env.E2E_WORKLOAD_GATEWAY_URL ?? 'ws://reeve-e2e-backend:8080',
    },
    'configure the Docker workload provider',
  )
  await saveWorkloadSelection(
    api,
    {
      provider: 'docker',
      mirrors: [
        {
          matchRegistry: 'ghcr.io',
          mirrorRegistry: process.env.E2E_MIRROR_REGISTRY ?? '127.0.0.1:5010',
          provider: 'docker',
        },
      ],
    },
    'select the Docker workload provider',
  )
}

export async function purgeOrphanedSimulators(api: APIRequestContext) {
  const response = await api.get('/api/workloads/orphans')
  if (!response.ok()) {
    return
  }

  const orphans = (await response.json()) as Array<{ instanceId: string; workloadId: string | null }>
  await Promise.all(orphans.map((orphan) => api.delete(`/api/workloads/orphans/${orphan.instanceId}`)))
}

async function publishSimulatorPort(api: APIRequestContext, portWaitMs = 120_000) {
  let lastPutStatus = 'not sent'
  const readSimulator = async () => {
    const response = await api.get('/api/workloads')
    if (!response.ok()) return null
    const body = (await response.json()) as {
      instances: Array<{ id: string; workloadId: string; state?: string; stateMessage?: string; resolvedParameters?: Record<string, string> }>
    }
    return body.instances.find((instance) => instance.workloadId === 'simulator') ?? null
  }

  if (!KUBERNETES_STACK) {
    try {
      await waitFor(`simulator host port ${SIMULATOR_HOST_PORT}`, async () => {
        const current = await readSimulator()
        if (!current) return false
        if (current.resolvedParameters?.['port.http.hostPort'] === String(SIMULATOR_HOST_PORT)) return true

        const response = await api.put(`/api/workloads/${current.id}/parameters`, {
          data: { parameters: { 'port.http.hostPort': String(SIMULATOR_HOST_PORT) } },
        })
        lastPutStatus = String(response.status())
        return false
      }, portWaitMs)
    } catch (error) {
      throw new Error(`Failed to publish simulator port ${SIMULATOR_HOST_PORT}; last PUT status: ${lastPutStatus}.`, { cause: error })
    }
  }

  const simulator = await waitFor('the simulator workload row', readSimulator, portWaitMs)
  if (KUBERNETES_STACK) {
    await exposeSimulator(simulator.id)
  }

  const answers = async () => {
    try {
      return (await api.get(`${VIRTUAL_DEVICES_BASE_URL}/api/devices`)).ok()
    } catch {
      return false
    }
  }

  if (!(await waitFor('a settled simulator', answers, RECYCLE_GRACE_MS).catch(() => false))) {
    console.warn(`[virtual-devices] nothing is listening on ${VIRTUAL_DEVICES_BASE_URL} `
      + `(workload ${simulator.id} reads ${simulator.state ?? 'unknown'}: ${simulator.stateMessage ?? 'no message'}) — restarting it`)
    const restart = await api.post(`/api/workloads/${simulator.id}/restart`)
    if (!restart.ok()) {
      console.warn(`[virtual-devices] restart refused with ${restart.status()}: ${await restart.text()}`)
    }
  }

  await waitFor(`the simulator to answer on ${VIRTUAL_DEVICES_BASE_URL}`, async () => {
    const probe = await api.get(`${VIRTUAL_DEVICES_BASE_URL}/api/devices`)
    return probe.ok()
  }, portWaitMs)
}

// The plugin instance starts some time after the enable call returns, and its start closes the simulator's session
// for a fresh snapshot. A Healthy read before that drop is stale, so wait for the instance to run first, then count
// Healthy only once it has held across reads this far apart.
const SIMULATOR_HEALTHY_HOLD_MS = 3_000

export async function waitForSimulatorWorkloadHealthy(api: APIRequestContext, pluginInstanceId: string) {
  await waitForVirtualDevicesPluginHealthy(api, pluginInstanceId)

  let healthySince: number | null = null
  await waitFor('the simulator workload to stay Healthy', async () => {
    const response = await api.get('/api/workloads')
    const body = response.ok()
      ? ((await response.json()) as { instances: Array<{ workloadId: string; state?: string; stateMessage?: string | null }> })
      : { instances: [] }
    const simulator = body.instances.find((instance) => instance.workloadId === 'simulator')
    if (simulator?.state !== 'Healthy') {
      healthySince = null
      throw new Error(simulator
        ? `simulator reads ${simulator.state ?? 'no state'}: ${simulator.stateMessage ?? 'no message'}`
        : `no simulator workload (GET /api/workloads ${response.status()})`)
    }
    healthySince ??= Date.now()
    return Date.now() - healthySince >= SIMULATOR_HEALTHY_HOLD_MS
  }, SESSION_RECONNECT_WAIT_MS + SIMULATOR_HEALTHY_HOLD_MS)
}

async function waitForVirtualDevicesPluginHealthy(api: APIRequestContext, pluginInstanceId: string) {
  await waitFor('plugin to be healthy', async () => {
    const response = await api.get(`/api/plugins/instances/${pluginInstanceId}`)
    if (!response.ok()) return false
    const data = (await response.json()) as { healthStatus?: string }
    return data.healthStatus === 'Healthy'
  }, SESSION_RECONNECT_WAIT_MS)
}

export async function resyncVirtualDevices(api: APIRequestContext, pluginInstanceId: string) {
  await waitForVirtualDevicesPluginHealthy(api, pluginInstanceId)

  await waitFor('resync virtual devices plugin', async () => {
    const response = await api.post(`/api/plugins/instances/${pluginInstanceId}/resync`)
    if (!response.ok()) {
      return false
    }
    return true
  })
}

export async function waitForDeviceBySourceId(api: APIRequestContext, sourceId: string) {
  return waitFor(`device ${sourceId} discovery`, async () => {
    const response = await api.get('/api/devices')
    if (!response.ok()) {
      return null
    }
    const devices = (await response.json()) as Array<{ id: string; sourceId: string; friendlyName: string; deviceType: string }>
    return devices.find((device) => device.sourceId === sourceId)
  }, SESSION_RECONNECT_WAIT_MS)
}

export async function waitForDeviceHeardFrom(api: APIRequestContext, deviceId: string, since: Date) {
  await waitFor(`device ${deviceId} heard from after ${since.toISOString()}`, async () => {
    const response = await api.get('/api/devices')
    if (!response.ok()) {
      return false
    }
    const devices = (await response.json()) as Array<{ id: string; lastSeenAtUtc: string | null }>
    const lastSeen = devices.find((device) => device.id === deviceId)?.lastSeenAtUtc
    return lastSeen !== null && lastSeen !== undefined && new Date(lastSeen) > since
  }, 120_000, 1_000)
}
