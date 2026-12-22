import { expect, type APIRequestContext } from '@playwright/test'
import { json, saveWorkloadProviderEntry, saveWorkloadSelection, waitFor } from './api'
import { KUBE_MIRROR_REGISTRY, KUBE_NAMESPACE } from './env'
import { readWorkloadRows, refuseHeld } from './held-workload'

export const REPLICAS_POOL_ID = 'replicas'
export const REPLICAS_POOL_SIZE = 3

const POOL_API = '/api/plugins/pools'
const POOL_APPLICATION_TYPE = 'plugin-pool'
const POOL_READY_TIMEOUT_MS = 300_000

export interface ReplicatedPoolView {
  id: string
  connected: boolean
  isDefault: boolean
  replicas: number
  activeReplicas?: number | null
}

export async function readPools(api: APIRequestContext) {
  return json<ReplicatedPoolView[]>(await api.get(POOL_API), 'list the pools')
}

async function configureKubernetesProvider(api: APIRequestContext) {
  const current = await json<{ workloadOrchestrator?: { provider?: string } }>(
    await api.get('/api/integrations/workload-orchestrator'),
    'read the workload settings',
  )
  if (current.workloadOrchestrator?.provider === 'kubernetes') {
    return
  }
  await saveWorkloadProviderEntry(
    api,
    'kubernetes',
    { connectionMode: 'inCluster', namespace: KUBE_NAMESPACE },
    'configure the Kubernetes workload provider',
  )
  await saveWorkloadSelection(
    api,
    {
      provider: 'kubernetes',
      mirrors: [{ matchRegistry: 'ghcr.io', mirrorRegistry: KUBE_MIRROR_REGISTRY, provider: 'kubernetes' }],
    },
    'select the Kubernetes workload provider',
  )
}

async function requiredPoolParameters(api: APIRequestContext) {
  const types = await json<Array<{ typeId: string; deploymentJson: string }>>(
    await api.get('/api/applications/types'),
    'list the application types',
  )
  const type = types.find((candidate) => candidate.typeId === POOL_APPLICATION_TYPE)
  expect(type, 'the plugin-pool application type').toBeDefined()
  const { workloads } = JSON.parse(type!.deploymentJson) as {
    workloads: Array<{ id: string; parameters?: Array<{ name: string; required?: boolean; default?: string | number | boolean }> }>
  }
  const workload = workloads.find((candidate) => candidate.id === POOL_APPLICATION_TYPE)
  expect(workload, 'the plugin-pool workload of its application type').toBeDefined()
  return Object.fromEntries(
    (workload!.parameters ?? [])
      .filter((parameter) => parameter.required)
      .map((parameter) => [parameter.name, String(parameter.default ?? '')]),
  )
}

async function deployReplicatedPool(api: APIRequestContext) {
  const parameters = await requiredPoolParameters(api)
  const preview = await json<{ requirementsFingerprint?: string }>(
    await api.post(`/api/applications/types/${POOL_APPLICATION_TYPE}/preview`, { data: { parameters } }),
    'preview the plugin-pool application',
  )
  expect(preview.requirementsFingerprint, 'the pool preview holds a requirements fingerprint').toBeTruthy()
  const response = await api.post(POOL_API, {
    data: {
      id: REPLICAS_POOL_ID,
      name: 'E2E replicated pool',
      replicas: REPLICAS_POOL_SIZE,
      parameters,
      requirementsFingerprint: preview.requirementsFingerprint,
    },
  })
  expect(response.status(), `deploy the pool ${REPLICAS_POOL_ID}: ${await response.text()}`).toBe(201)
}

export async function ensureReplicatedPool(api: APIRequestContext) {
  if (!(await readPools(api)).some((pool) => pool.id === REPLICAS_POOL_ID)) {
    await deployReplicatedPool(api)
  }

  const ready = await waitFor(
    `the pool ${REPLICAS_POOL_ID} connected with ${REPLICAS_POOL_SIZE} active replicas`,
    async () => {
      for (const workload of await readWorkloadRows(api)) {
        if (workload.pluginTypeId === POOL_APPLICATION_TYPE) {
          refuseHeld(workload)
        }
      }
      const pool = (await readPools(api)).find((candidate) => candidate.id === REPLICAS_POOL_ID)
      if (pool?.connected && pool.activeReplicas === REPLICAS_POOL_SIZE) {
        return pool
      }
      throw new Error(`the pool reads ${JSON.stringify(pool)}`)
    },
    POOL_READY_TIMEOUT_MS,
    2_000,
  )

  if (!ready.isDefault) {
    const response = await api.post(`${POOL_API}/${REPLICAS_POOL_ID}/default`)
    expect(response.status(), `make ${REPLICAS_POOL_ID} the default pool`).toBe(204)
  }

  const unplaced = await json<Array<{ pluginTypeId: string }>>(await api.get(`${POOL_API}/unplaced`), 'list the unplaced types')
  for (const type of unplaced) {
    await waitFor(`${type.pluginTypeId} placed in ${REPLICAS_POOL_ID}`, async () => {
      const response = await api.put(`${POOL_API}/${REPLICAS_POOL_ID}/types/${type.pluginTypeId}`)
      if (!response.ok()) {
        throw new Error(`the assignment answered ${response.status()}: ${await response.text()}`)
      }
      return true
    }, 60_000, 1_000)
  }
}

export async function ensureKubernetesSubstrate(api: APIRequestContext) {
  await configureKubernetesProvider(api)
  await ensureReplicatedPool(api)
}

export async function replicatedPoolWorkloadId(api: APIRequestContext) {
  const { instances } = await json<{ instances: Array<{ id: string; pluginTypeId: string }> }>(
    await api.get('/api/workloads'),
    'list the workloads',
  )
  const pools = instances.filter((instance) => instance.pluginTypeId === POOL_APPLICATION_TYPE)
  expect(pools.length, 'the plugin-pool workloads of the stack').toBe(1)
  return pools[0].id
}
