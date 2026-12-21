import { expect, test, type APIRequestContext } from '@playwright/test'
import { json, newApiContext, newVirtualDevicesContext } from './support/api'
import { KUBERNETES_STACK } from './support/env'
import { expectVirtualDeviceState, resetDatabase, seedDevice } from './support/functional-fixtures'
import {
  deletePod,
  requireWorkloadPods,
  restartWorkloadDeployment,
  waitForPodDeletion,
  workloadPodOn,
} from './support/kubernetes'
import { readPlacement } from './support/placement'
import {
  createProbeInstance,
  ensureProbeInstalled,
  PROBE_TYPE_ID,
  removeProbeInstances,
  runHeldProbe,
} from './support/probe-plugin'
import { readPools, REPLICAS_POOL_ID, REPLICAS_POOL_SIZE, replicatedPoolWorkloadId } from './support/pools'

const ANSWER_DEADLINE_MS = 60_000
const POD_REPLACEMENT_DEADLINE_MS = 180_000
const ROLLOUT_DEADLINE_SECONDS = 240
const PLACEMENT_ATTEMPTS = 8
const VIRTUAL_DEVICES_TYPE_ID = 'virtual-devices'

test.describe('a pooled virtual device on a pool of several replicas', () => {
  test.skip(!KUBERNETES_STACK, 'Runs only on the Kubernetes stack: set E2E_WORKLOAD_PROVIDER=kubernetes (.github/workflows/e2e-kubernetes.yml).')
  test.describe.configure({ timeout: 420_000 })

  let api: APIRequestContext
  let virtual: APIRequestContext
  let device: { id: string; sourceId: string }
  let poolWorkloadId: string

  test.beforeEach(async () => {
    api = await newApiContext()
    virtual = await newVirtualDevicesContext()
    await resetDatabase(api)
    device = await seedDevice(api, 'Light', `Replicas light ${Date.now()}`)
    poolWorkloadId = await replicatedPoolWorkloadId(api)
  })

  test.afterEach(async () => {
    await virtual?.dispose()
    await api?.dispose()
  })

  async function commandOutcome(on: boolean) {
    const command = await api.post(`/api/devices/${device.id}/canonical-commands`, {
      data: { deviceType: 'Light', values: [{ key: 'light.isOn', kind: 'Toggle', boolValue: on }] },
    })
    if (!command.ok()) {
      return `command refused with ${command.status()}`
    }
    const simulated = await virtual.get(`/api/devices/${device.sourceId}`)
    if (!simulated.ok()) {
      return `simulator answered ${simulated.status()}`
    }
    const state = ((await simulated.json()) as { state?: { on?: boolean } }).state
    return state?.on === on ? 'answered' : `simulator reads on=${String(state?.on)}`
  }

  async function expectDeviceAnswers(on: boolean) {
    await expect
      .poll(() => commandOutcome(on), { timeout: ANSWER_DEADLINE_MS, intervals: [1_000, 2_000, 3_000] })
      .toBe('answered')
    await expectVirtualDeviceState(virtual, device.sourceId, { on }, 5_000)
  }

  async function virtualDevicesInstanceId() {
    const instances = await json<Array<{ id: string; pluginTypeId: string }>>(
      await api.get('/api/plugins/instances'),
      'get plugin instances',
    )
    const instance = instances.find((candidate) => candidate.pluginTypeId === VIRTUAL_DEVICES_TYPE_ID)
    expect(instance, 'the virtual devices instance').toBeDefined()
    return instance!.id
  }

  test('a deleted pool pod is replaced and the device answers commands again within a minute @replicas', async () => {
    await expectDeviceAnswers(true)
    const instanceId = await virtualDevicesInstanceId()
    const before = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    const host = (await readPlacement(api, instanceId, VIRTUAL_DEVICES_TYPE_ID)).instance
    expect(host, 'the virtual devices instance is activated in the pool').not.toBeNull()
    const victim = (await workloadPodOn(poolWorkloadId, host!.ip)).name

    const deletedAt = Date.now()
    await deletePod(victim)
    await expect
      .poll(
        async () => {
          try {
            const { instance } = await readPlacement(api, instanceId, VIRTUAL_DEVICES_TYPE_ID)
            if (!instance || instance.address === host!.address) {
              return `the instance is ${instance ? `still on ${instance.address}` : 'not activated'}`
            }
            return await commandOutcome(false)
          } catch (error) {
            return String(error)
          }
        },
        { timeout: ANSWER_DEADLINE_MS - (Date.now() - deletedAt), intervals: [1_000] },
      )
      .toBe('answered')

    await expect
      .poll(async () => {
        const pools = await readPools(api)
        return pools.find((pool) => pool.id === REPLICAS_POOL_ID)?.activeReplicas
      }, { timeout: POD_REPLACEMENT_DEADLINE_MS, intervals: [2_000] })
      .toBe(REPLICAS_POOL_SIZE)
    await waitForPodDeletion(victim)
    const after = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    expect(after, `the deleted pod ${victim} is gone`).not.toContain(victim)
    expect(after.filter((name) => !before.includes(name)), 'one new pod took its place').toHaveLength(1)
  })

  test('a rolling restart of the pool replaces every pod and the device answers before and after @replicas', async () => {
    await expectDeviceAnswers(true)
    const before = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)

    await restartWorkloadDeployment(poolWorkloadId, ROLLOUT_DEADLINE_SECONDS)

    const after = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    expect(after.filter((name) => before.includes(name)), 'no pod of the old rollout is left').toEqual([])
    await expect
      .poll(async () => (await readPools(api)).find((pool) => pool.id === REPLICAS_POOL_ID)?.activeReplicas, {
        timeout: POD_REPLACEMENT_DEADLINE_MS,
        intervals: [2_000],
      })
      .toBe(REPLICAS_POOL_SIZE)

    await expectDeviceAnswers(false)
  })

  test('an action step reaches the instance from a type scope on another silo @replicas', async () => {
    await ensureProbeInstalled(api)
    const tried: string[] = []
    try {
      for (let attempt = 0; attempt < PLACEMENT_ATTEMPTS; attempt++) {
        const instanceId = await createProbeInstance(api)
        const { held, result } = await runHeldProbe(api, instanceId)
        const instance = held.instance!
        const [scope] = held.scopes
        if (scope.address === instance.address) {
          tried.push(`instance and scope on ${instance.address}`)
          continue
        }

        const instancePod = await workloadPodOn(poolWorkloadId, instance.ip)
        const scopePod = await workloadPodOn(poolWorkloadId, scope.ip)
        expect(scopePod.name, 'the scope and the instance are in different pods').not.toBe(instancePod.name)
        expect(result.done, 'the action flow finished').toBe(true)
        expect(result.actionResult?.instanceId, 'the step answered from the instance').toBe(instanceId)
        expect(result.actionResult?.machine, 'the step ran in the pod of the instance').toBe(instancePod.name)
        const after = (await readPlacement(api, instanceId, PROBE_TYPE_ID)).instance
        expect(after?.address, 'the instance stayed on its silo while the flow ran').toBe(instance.address)
        return
      }
      throw new Error(
        `no attempt of ${PLACEMENT_ATTEMPTS} had the scope and the instance on different silos: ${tried.join('; ')}`,
      )
    } finally {
      await removeProbeInstances(api)
    }
  })
})
