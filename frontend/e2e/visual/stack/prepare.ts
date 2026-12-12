import { API, SIMULATOR } from './env.ts'
import { request, type APIRequestContext } from '@playwright/test'
import { createScene, createUser, json, login, newApiContext, waitFor } from '../../support/api'
import { ADMIN_PASSWORD, ADMIN_USERNAME } from '../../support/env'
import { resetDatabase } from '../../support/seed'
import { resyncVirtualDevices } from '../../support/virtual-devices'
import { createAutomationFixture } from './content'
import { DEVICES, HISTORY_HOURS, NOW, ROOMS, SCENE_STEP, type SimDevice } from './household'
import { PASSWORD, USERS, seedId, type SeedStamp } from './world.ts'

const hour = 3_600_000
const start = new Date(NOW.getTime() - HISTORY_HOURS * hour)

interface Row {
  deviceSourceId: string
  logicalDeviceId: string
  externalId: string
  health: string
  capturedAtUtc: string | null
  canonicalState: unknown
}

async function setClock(api: APIRequestContext, at: Date): Promise<void> {
  const response = await api.post('/api/test/clock', { data: { nowUtc: at.toISOString() } })
  if (!response.ok()) throw new Error(`set the test clock: ${response.status()}`)
  await login(api, ADMIN_USERNAME, ADMIN_PASSWORD)
}

async function simulatorCall(sim: APIRequestContext, method: 'post' | 'patch', url: string, data: unknown): Promise<void> {
  const response = await sim[method](url, { data })
  if (!response.ok()) throw new Error(`simulator ${url}: ${response.status()} ${await response.text()}`)
}

const withoutNulls = (state: Record<string, unknown>) => Object.fromEntries(Object.entries(state).filter(([, value]) => value !== null))

function validateHousehold(): void {
  const ids = new Set<string>()
  for (const device of DEVICES) {
    if (ids.has(device.id)) throw new Error(`duplicate device id ${device.id}`)
    ids.add(device.id)
    if (Object.keys(device.state).length === 0) throw new Error(`${device.id} has no state`)
    if (device.gap && (device.gap[0] < 1 || device.gap[1] >= HISTORY_HOURS || device.gap[0] > device.gap[1])) throw new Error(`${device.id}: a gap must lie inside steps 1 to ${HISTORY_HOURS - 1}`)
    for (const [key, value] of Object.entries(device.history?.(HISTORY_HOURS) ?? {})) {
      if (JSON.stringify(device.state[key]) !== JSON.stringify(value)) throw new Error(`${device.id}: history step ${HISTORY_HOURS} says ${key}=${JSON.stringify(value)}, the resting state ${JSON.stringify(device.state[key])}`)
    }
  }
}

async function sourceRows(api: APIRequestContext): Promise<Row[]> {
  return json<Row[]>(await api.get('/api/devices/sources'), 'list physical devices')
}

interface Detail {
  health: string
  lastSeenAtUtc: string
  lastHeardAtUtc: string | null
  capturedAtUtc: string | null
  workloadObservation?: Array<{ workloadInstanceId: string; availability: string; complete: boolean }> | null
}

async function sourceDetail(api: APIRequestContext, sourceId: string): Promise<Detail | null> {
  const response = await api.get(`/api/devices/sources/${sourceId}`)
  return response.ok() ? ((await response.json()) as Detail) : null
}

async function sourceRow(api: APIRequestContext, sourceId: string): Promise<Row | null> {
  const response = await api.get(`/api/devices/sources/${sourceId}`)
  return response.ok() ? ((await response.json()) as Row) : null
}

async function heard(api: APIRequestContext, sources: Map<string, string>, device: SimDevice, at: Date): Promise<void> {
  await waitFor(`${device.id} to be heard at ${at.toISOString()}`, async () => {
    const seen = (await sourceRow(api, sources.get(device.id)!))?.capturedAtUtc
    return Boolean(seen) && new Date(seen!).getTime() === at.getTime()
  }, 30_000, 100)
}

const workloadHeld = (details: Array<Detail | null>) => {
  const observed = details.flatMap((d) => d?.workloadObservation ?? [])
  return observed.length > 0 && observed.every((w) => (w.availability === 'Local' || w.availability === 'Replicated') && w.complete)
}

async function awaitWorkloadHeld(api: APIRequestContext, sourceId: string, label: string): Promise<void> {
  let logged = false
  await waitFor(`the workload session to be held before ${label}`, async () => {
    const detail = await sourceDetail(api, sourceId)
    if (workloadHeld([detail])) return true
    const seen = (detail?.workloadObservation ?? []).map((w) => `${w.availability}${w.complete ? '' : ' incomplete'}`).join(', ') || 'no workload observed'
    if (!logged) console.log(`seed: the workload session is not held before ${label} (${seen}); waiting`)
    logged = true
    throw new Error(`not held: ${seen}`)
  }, 120_000, 500)
}

async function commandEchoed(api: APIRequestContext, sourceId: string, before: unknown, label: string): Promise<void> {
  await waitFor(`the echo of ${label}`, async () => JSON.stringify((await sourceRow(api, sourceId))?.canonicalState) !== JSON.stringify(before), 30_000, 100)
}

async function runScene(api: APIRequestContext, sceneId: string, driven: string[]): Promise<void> {
  for (const id of driven) await awaitWorkloadHeld(api, id, `the scene on ${id}`)
  const before = await Promise.all(driven.map(async (id) => (await sourceRow(api, id))?.canonicalState))
  const result = await json<{ dispatchedActionCount: number; skippedActions?: unknown[] }>(await api.post(`/api/scenes/${sceneId}/activate`), 'run the scene')
  if (result.skippedActions?.length) throw new Error(`the scene skipped actions: ${JSON.stringify(result.skippedActions)}`)
  await Promise.all(driven.map((id, i) => commandEchoed(api, id, before[i], `the scene on ${id}`)))
}

async function emptySimulator(sim: APIRequestContext): Promise<void> {
  for (let attempt = 0; attempt < 10; attempt++) {
    if ((await sim.post('/api/reset', { data: {} }).catch(() => null))?.ok()) return
    await new Promise((resolve) => setTimeout(resolve, 1_000))
  }
}

const SETTLE_QUIET_MS = 35_000

async function settle(api: APIRequestContext, sources: Map<string, string>): Promise<void> {
  let previous = ''
  const began = Date.now()
  let since = began
  console.log(`settle: waiting for the stack to stay unchanged for ${SETTLE_QUIET_MS / 1000} s`)
  await waitFor(`the stack to stay unchanged for ${SETTLE_QUIET_MS / 1000} s after the seed`, async () => {
    const details = await Promise.all(DEVICES.map((d) => sourceDetail(api, sources.get(d.id)!)))
    if (details.some((d) => d === null)) return false
    const observed = details.flatMap((d) => d!.workloadObservation ?? [])
    const held = workloadHeld(details)
    const sessions = await Promise.all([...new Set(observed.map((w) => w.workloadInstanceId))].map(async (id) => (await api.get(`/api/workloads/${id}/session-diagnostics`)).text()))
    const now = JSON.stringify([details.map((d) => [d!.health, d!.lastSeenAtUtc, d!.lastHeardAtUtc, d!.capturedAtUtc, d!.workloadObservation]), sessions])
    if (!held || now !== previous) {
      if (previous !== '') console.log(`settle: the stack moved ${Math.round((Date.now() - began) / 1000)} s in (${held ? 'state changed' : 'a workload is not held here'}); the quiet window restarts`)
      since = Date.now()
    }
    previous = now
    return held && Date.now() - since >= SETTLE_QUIET_MS
  }, 180_000, 1_000)
}

type SceneStep = [deviceId: string, capabilityKey: string, value: unknown]

async function enableVirtualDevices(api: APIRequestContext, sim: APIRequestContext): Promise<string> {
  const instances = await json<Array<{ id: string; pluginTypeId: string }>>(await api.get('/api/plugins/instances'), 'list instances')
  const instance = instances.find((i) => i.pluginTypeId === 'virtual-devices')
  if (!instance) throw new Error('the virtual-devices instance is missing')
  for (const isEnabled of [false, true]) {
    const toggled = await api.put(`/api/plugins/instances/${instance.id}/enabled`, { data: { isEnabled } })
    if (!toggled.ok()) throw new Error(`could not set the instance to enabled=${isEnabled}: ${toggled.status()}`)
  }
  await resyncVirtualDevices(api, instance.id)
  const leftover = await waitFor('the simulator', async () => {
    const listed = await sim.get('/api/devices').catch(() => null)
    return listed?.ok() ? ((await listed.json().catch(() => null)) as unknown[] | null) : null
  }, 180_000, 1_000)
  if (leftover.length > 0) throw new Error(`the simulator still holds ${leftover.length} devices after its reset`)
  return instance.id
}

async function addSimulatedDevices(sim: APIRequestContext): Promise<void> {
  for (const device of DEVICES) {
    await simulatorCall(sim, 'post', '/api/devices', {
      sourceId: device.id, friendlyName: device.name, deviceType: device.type, online: true, tags: ['silent'],
      state: { ...device.state, ...device.history?.(0) }, features: device.features ?? null, room: null,
    })
  }
}

async function discoverSources(api: APIRequestContext): Promise<Map<string, string>> {
  const known = await waitFor('every demo device to be discovered', async () => {
    const found = await sourceRows(api)
    const foundIds = new Set(found.map((f) => f.externalId))
    return DEVICES.every((d) => foundIds.has(d.id)) ? found : null
  }, 120_000, 1_000)
  return new Map(known.map((d) => [d.externalId, d.deviceSourceId]))
}

async function createDemoScenes(api: APIRequestContext, logical: Map<string, string>): Promise<Map<string, string>> {
  const action = (id: string, capabilityKey: string, value: unknown) => ({ deviceId: logical.get(id)!, capabilityKey, targetValueJson: JSON.stringify(typeof value === 'boolean' ? { kind: 'Toggle', boolValue: value } : { kind: 'Number', numberValue: value }) })
  const scenes: Array<[string, string, SceneStep[]]> = [
    ['Good morning', 'Lights on and the living room warmed to 22 °C', [['living-ceiling', 'light.isOn', true], ['kitchen-counter', 'light.isOn', true], ['living-thermostat', 'climate.targetTemperature', 22]]],
    ['Movie night', 'Dim the living room and switch on the TV', [['living-ceiling', 'light.brightness', 20], ['living-tv', 'outlet.channels[0].isOn', true]]],
    ['Away', 'Lights and the TV off', [['living-ceiling', 'light.isOn', false], ['kitchen-counter', 'light.isOn', false], ['living-tv', 'outlet.channels[0].isOn', false]]],
    ['Bedtime', 'Bedside lamp off, night light on', [['bedroom-bedside', 'light.isOn', false], ['kids-night-light', 'light.isOn', true]]],
    ['Dinner', 'Living room light at 55 %', [['living-ceiling', 'light.brightness', 55]]],
  ]
  const created = new Map<string, string>()
  for (const [name, description, actions] of scenes) created.set(name, (await createScene(api, name, description, actions.map((a) => action(...a)))).id)
  return created
}

function isSilentAt(device: SimDevice, step: number): boolean {
  return (device.quietAfter !== undefined && step > device.quietAfter) || (device.gap !== undefined && step >= device.gap[0] && step <= device.gap[1])
}

function historyPatch(device: SimDevice, step: number, last: boolean): Record<string, unknown> | null {
  if (isSilentAt(device, step)) return null
  if (last) return withoutNulls({ ...device.state, ...device.history?.(step) })
  if (device.history) return withoutNulls(device.history(step))
  return device.quietAfter === step ? withoutNulls(device.state) : null
}

async function sendScriptedCommand(api: APIRequestContext, sources: Map<string, string>, device: SimDevice, step: number): Promise<void> {
  const command = device.commands?.[step - 1]
  if (!command) return
  const sourceId = sources.get(device.id)!
  await awaitWorkloadHeld(api, sourceId, `${command.key} on ${device.id} at step ${step}`)
  const before = (await sourceRow(api, sourceId))?.canonicalState
  const sent = await api.post(`/api/devices/sources/${sourceId}/canonical-commands/by-value`, { data: { values: { [command.key]: command.value } } })
  const outcome = await json<{ status: string; failureReason?: string | null }>(sent, `command ${command.key} on ${device.id}`)
  if (outcome.status !== 'Accepted') throw new Error(`command ${command.key} on ${device.id} is ${outcome.status}: ${outcome.failureReason ?? 'no reason given'}`)
  await commandEchoed(api, sourceId, before, `${command.key}=${JSON.stringify(command.value)} on ${device.id} at step ${step}`)
}

async function replayHistory(api: APIRequestContext, sim: APIRequestContext, sources: Map<string, string>, created: Map<string, string>): Promise<void> {
  for (let step = 1; step <= HISTORY_HOURS; step++) {
    const at = new Date(start.getTime() + step * hour)
    await setClock(api, at)
    const last = step === HISTORY_HOURS
    for (const device of DEVICES) {
      const patch = historyPatch(device, step, last)
      if (patch && Object.keys(patch).length > 0) {
        await simulatorCall(sim, 'patch', `/api/devices/${device.id}/state`, { state: patch })
        await heard(api, sources, device, at)
      }
    }
    for (const device of DEVICES) {
      if (!isSilentAt(device, step) && !last) await sendScriptedCommand(api, sources, device, step)
    }
    if (step === SCENE_STEP) await runScene(api, created.get('Good morning')!, ['living-thermostat', 'kitchen-counter'].map((id) => sources.get(id)!))
  }
}

async function takeOfflineDevicesDown(api: APIRequestContext, sim: APIRequestContext, sources: Map<string, string>): Promise<void> {
  for (const device of DEVICES.filter((d) => d.offline)) {
    await simulatorCall(sim, 'patch', `/api/devices/${device.id}/availability`, { online: false })
    await waitFor(`${device.id} to be unavailable`, async () => (await sourceRow(api, sources.get(device.id)!))?.health === 'Offline', 30_000, 200)
  }
}

async function createRoomsAndAssignDevices(api: APIRequestContext, logical: Map<string, string>): Promise<void> {
  const rooms = new Map<string, string>()
  for (const [i, name] of ROOMS.entries()) {
    rooms.set(name, (await json<{ id: string }>(await api.post('/api/rooms', { data: { name, sortOrder: i, icon: null } }), `create room ${name}`)).id)
  }
  for (const device of DEVICES.filter((d) => d.room)) {
    await json(await api.put(`/api/devices/${logical.get(device.id)}/assignment`, { data: { roomId: rooms.get(device.room!) } }), `assign ${device.id}`)
  }
}

async function seedViewUsers(api: APIRequestContext, logical: Map<string, string>, stamp: SeedStamp): Promise<void> {
  const adminRole = (await json<Array<{ id: string; name: string }>>(await api.get('/api/admin/roles'), 'list roles')).find((r) => r.name === 'Administrator')!
  for (const [mode, who, displayName] of [['basic', USERS.basic, 'Anna'], ['advanced', USERS.advanced, 'Tom']] as const) {
    await createUser(api, who.userName, displayName, PASSWORD, [adminRole.id])
    const session = await request.newContext({ baseURL: API })
    await json(await session.post('/api/auth/login', { data: who }), `log in as ${who.userName}`)
    for (const [what, response] of [
      ['skip onboarding', await session.post('/api/users/me/onboarding/skip', { data: {} })],
      [`set the ${mode} view`, await session.put('/api/users/me/preferences', { data: { favoriteDeviceIds: ['kitchen-coffee', 'living-tv'].map((id) => logical.get(id)!), customProperties: { viewMode: mode, seed: stamp } } })],
    ] as const) if (!response.ok()) throw new Error(`${what}: ${response.status()}`)
    await createAutomationFixture(session)
    await session.dispose()
  }
}

export async function prepareStack(): Promise<void> {
  validateHousehold()
  const sim = await request.newContext({ baseURL: SIMULATOR })
  await emptySimulator(sim)
  const anonymous = await request.newContext({ baseURL: API })
  const unfrozen = await anonymous.post('/api/test/clock/reset')
  if (!unfrozen.ok()) throw new Error(`reset the test clock to the present: ${unfrozen.status()}`)
  await anonymous.dispose()
  const api = await newApiContext()
  await resetDatabase(api)
  await setClock(api, start)

  const instanceId = await enableVirtualDevices(api, sim)
  await addSimulatedDevices(sim)
  const sources = await discoverSources(api)
  for (const device of DEVICES) await heard(api, sources, device, start)

  const logical = new Map((await sourceRows(api)).map((r) => [r.externalId, r.logicalDeviceId]))
  const created = await createDemoScenes(api, logical)

  await replayHistory(api, sim, sources, created)
  await takeOfflineDevicesDown(api, sim, sources)
  await createRoomsAndAssignDevices(api, logical)

  const pluginVersion = (await json<{ installedVersion?: string }>(await api.get(`/api/plugins/instances/${instanceId}`), 'read the instance')).installedVersion ?? 'unknown'
  const stamp: SeedStamp = { id: seedId(), seededAt: new Date().toISOString(), pluginVersion }
  await seedViewUsers(api, logical, stamp)
  await settle(api, sources)
  await sim.dispose()
  await api.dispose()
}
