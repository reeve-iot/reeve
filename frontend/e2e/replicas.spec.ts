import { expect, test, type APIRequestContext } from '@playwright/test'
import { newApiContext, newVirtualDevicesContext } from './support/api'
import { KUBERNETES_STACK } from './support/env'
import { expectVirtualDeviceState, resetDatabase, seedDevice } from './support/functional-fixtures'
import { deletePod, requireWorkloadPods, restartWorkloadDeployment } from './support/kubernetes'
import { readPools, REPLICAS_POOL_ID, REPLICAS_POOL_SIZE, replicatedPoolWorkloadId } from './support/pools'

const ANSWER_DEADLINE_MS = 60_000
const POD_REPLACEMENT_DEADLINE_MS = 180_000
const ROLLOUT_DEADLINE_SECONDS = 240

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

  async function expectDeviceAnswers(on: boolean) {
    await expect
      .poll(
        async () => {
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
        },
        { timeout: ANSWER_DEADLINE_MS, intervals: [1_000, 2_000, 3_000] },
      )
      .toBe('answered')
    await expectVirtualDeviceState(virtual, device.sourceId, { on }, 5_000)
  }

  test('a deleted pool pod is replaced and the device answers commands again within a minute @replicas', async () => {
    await expectDeviceAnswers(true)
    const before = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    const victim = before[0]

    await deletePod(victim)

    await expect
      .poll(async () => {
        const pools = await readPools(api)
        return pools.find((pool) => pool.id === REPLICAS_POOL_ID)?.activeReplicas
      }, { timeout: POD_REPLACEMENT_DEADLINE_MS, intervals: [2_000] })
      .toBe(REPLICAS_POOL_SIZE)
    const after = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    expect(after, `the deleted pod ${victim} is gone`).not.toContain(victim)
    expect(after.filter((name) => !before.includes(name)), 'one new pod took its place').toHaveLength(1)

    await expectDeviceAnswers(false)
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
})
