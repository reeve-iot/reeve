import { expect, test, type APIRequestContext } from '@playwright/test'
import { FatalWaitError, json, newApiContext, newVirtualDevicesContext, waitFor } from './support/api'
import { KUBERNETES_STACK } from './support/env'
import { expectVirtualDeviceState, resetDatabase, seedDevice } from './support/functional-fixtures'
import {
  deletePod,
  requireWorkloadPods,
  restartWorkloadDeployment,
  waitForPodDeletion,
  workloadPodOn,
  workloadPods,
} from './support/kubernetes'
import { describeSilos, readPlacement, requirePlacement, type SiloPlacement } from './support/placement'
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
const ACCEPTED_STATUSES = ['Accepted', 'Succeeded']
const SIMULATOR_DEADLINE_MS = 30_000
const PLUGIN_START_DEADLINE_MS = 30_000
const COMMAND_ATTEMPT_LIMIT_MS = 10_000

interface CommandAttempt {
  at: string
  durationMs: number
  status: number | null
  body: string
  accepted: boolean
}

function refusedBeforeDelivery(attempt: CommandAttempt, instanceId: string) {
  if (attempt.status !== 502) {
    return false
  }
  const problem = JSON.parse(attempt.body) as { errorCode?: string; detail?: string }
  if (problem.errorCode !== 'device.command.failed') {
    return false
  }
  return problem.detail === `The command was not carried out: The instance ${instanceId.replaceAll('-', '')} is not running in this pool.`
    || (problem.detail?.includes('was not delivered to the simulator (outcome=NoSession)') ?? false)
}

test.describe('a pooled virtual device on a pool of several replicas', () => {
  test.skip(!KUBERNETES_STACK, 'Runs only on the Kubernetes stack: set E2E_WORKLOAD_PROVIDER=kubernetes (.github/workflows/e2e-kubernetes.yml).')
  test.describe.configure({ timeout: 420_000 })

  let api: APIRequestContext
  let virtual: APIRequestContext
  let device: { id: string; sourceId: string }
  let poolWorkloadId: string
  let refusedAttempts: CommandAttempt[]

  test.beforeEach(async () => {
    refusedAttempts = []
    api = await newApiContext()
    virtual = await newVirtualDevicesContext()
    await resetDatabase(api)
    device = await seedDevice(api, 'Light', `Replicas light ${Date.now()}`)
    poolWorkloadId = await replicatedPoolWorkloadId(api)
  })

  test.afterEach(async () => {
    await test.info().attach('refused-command-attempts', {
      body: JSON.stringify(refusedAttempts, null, 2),
      contentType: 'application/json',
    })
    await virtual?.dispose()
    await api?.dispose()
  })

  async function sendCommand(on: boolean, timeout?: number): Promise<CommandAttempt> {
    const at = new Date().toISOString()
    const startedAt = Date.now()
    let status: number | null = null
    let body: string
    let accepted = false
    try {
      const response = await api.post(`/api/devices/${device.id}/canonical-commands`, {
        data: { deviceType: 'Light', values: [{ key: 'light.isOn', kind: 'Toggle', boolValue: on }] },
        timeout,
      })
      status = response.status()
      body = await response.text()
      accepted = response.ok() && ACCEPTED_STATUSES.includes((JSON.parse(body) as { status: string }).status)
    } catch (error) {
      body = String(error)
    }
    const attempt = { at, durationMs: Date.now() - startedAt, status, body, accepted }
    if (!accepted) {
      refusedAttempts.push(attempt)
      console.log(`refused command attempt: ${JSON.stringify(attempt)}`)
    }
    return attempt
  }

  async function commandOutcome(on: boolean) {
    const attempt = await sendCommand(on)
    if (!attempt.accepted) {
      return `command refused with ${attempt.status}: ${attempt.body}`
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
    let host!: SiloPlacement
    await expect
      .poll(async () => {
        const placement = await readPlacement(api, instanceId, VIRTUAL_DEVICES_TYPE_ID)
        if (!placement.settled) {
          return placement.message
        }
        if (placement.instances.length !== 1) {
          return `the instance is on ${describeSilos(placement.instances)}`
        }
        host = placement.instances[0]
        return 'on one silo'
      }, { message: 'the virtual devices instance is activated on exactly one silo of the pool' })
      .toBe('on one silo')
    const victim = (await workloadPodOn(poolWorkloadId, host.ip)).name

    const deletedAt = Date.now()
    await deletePod(victim)
    await expect
      .poll(
        async () => {
          const placement = await readPlacement(api, instanceId, VIRTUAL_DEVICES_TYPE_ID)
          if (!placement.settled) {
            return placement.message
          }
          if (placement.instances.length !== 1 || placement.instances[0].address === host.address) {
            return `the instance is on ${describeSilos(placement.instances)}`
          }
          return commandOutcome(false)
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
    for (const name of before) {
      await waitForPodDeletion(name)
    }

    const after = await requireWorkloadPods(poolWorkloadId, REPLICAS_POOL_SIZE)
    expect(after.filter((name) => before.includes(name)), 'no pod of the old rollout is left').toEqual([])
    await expect
      .poll(async () => (await readPools(api)).find((pool) => pool.id === REPLICAS_POOL_ID)?.activeReplicas, {
        timeout: POD_REPLACEMENT_DEADLINE_MS,
        intervals: [2_000],
      })
      .toBe(REPLICAS_POOL_SIZE)

    const instanceId = await virtualDevicesInstanceId()
    await expect
      .poll(async () => {
        const placement = await readPlacement(api, instanceId, VIRTUAL_DEVICES_TYPE_ID)
        if (!placement.settled) {
          return placement.message
        }
        const { instances } = placement
        const ips = (await workloadPods(poolWorkloadId)).map((pod) => pod.ip)
        return instances.length === 1 && ips.includes(instances[0].ip)
          ? 'on one new pod'
          : `the instance is on ${describeSilos(instances)}; pods ${ips.join(', ')}`
      }, { timeout: POD_REPLACEMENT_DEADLINE_MS, intervals: [1_000] })
      .toBe('on one new pod')

    await waitFor('the first command after the rollout to be accepted', async () => {
      const command = await sendCommand(false, COMMAND_ATTEMPT_LIMIT_MS)
      if (command.accepted) {
        return true
      }
      if (refusedBeforeDelivery(command, instanceId)) {
        throw new Error(`the command did not reach the simulator yet: ${command.body}`)
      }
      throw new FatalWaitError(`the command after the rollout failed: ${JSON.stringify(command)}`)
    }, PLUGIN_START_DEADLINE_MS, 1_000)
    await expectVirtualDeviceState(virtual, device.sourceId, { on: false }, SIMULATOR_DEADLINE_MS)
  })

  test('an action step reaches the instance from a type scope on another silo @replicas', async () => {
    await ensureProbeInstalled(api)
    const tried: string[] = []
    try {
      for (let attempt = 0; attempt < PLACEMENT_ATTEMPTS; attempt++) {
        const instanceId = await createProbeInstance(api)
        const { instance, scope, result } = await runHeldProbe(api, instanceId)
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
        const after = (await requirePlacement(api, instanceId, PROBE_TYPE_ID)).instances
        expect(after.map((silo) => silo.address), 'the instance stayed on its silo while the flow ran').toEqual([instance.address])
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
