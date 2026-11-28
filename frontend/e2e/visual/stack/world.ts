import crypto from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { request, type APIRequestContext } from '@playwright/test'
import { API } from './env.ts'

export interface Credentials { userName: string; password: string }

export const PASSWORD = 'Demo-Household-1!'
export const USERS = { basic: { userName: 'anna', password: PASSWORD }, advanced: { userName: 'tom', password: PASSWORD } } satisfies Record<string, Credentials>

export interface StackWorld {
  devices: Record<string, { logicalId: string; sourceId: string; name: string }>
  seed: SeedStamp
}

export interface SeedStamp {
  id: string
  seededAt: string
  pluginVersion: string
}

const dir = path.dirname(new URL(import.meta.url).pathname)
export const seedId = (): string =>
  crypto.createHash('sha256')
    .update(['household.ts', 'prepare.ts', 'content.ts', 'world.ts'].map((file) => fs.readFileSync(path.join(dir, file))).join('\u0000'))
    .digest('hex').slice(0, 12)

interface PhysicalRow { deviceSourceId: string; logicalDeviceId: string; externalId: string; displayName: string }

export async function loginAs(who: Credentials): Promise<APIRequestContext> {
  const session = await request.newContext({ baseURL: API })
  const response = await session.post('/api/auth/login', { data: who })
  if (!response.ok()) throw new Error(`sign in as ${who.userName}: ${response.status()}`)
  return session
}

export async function resolveWorld(deviceIds: string[]): Promise<StackWorld> {
  const session = await loginAs(USERS.advanced)
  try {
    const preferences = await session.get('/api/users/me/preferences')
    if (!preferences.ok()) throw new Error(`read preferences: ${preferences.status()}`)
    const stamp = ((await preferences.json()) as { customProperties?: { seed?: SeedStamp } }).customProperties?.seed
    if (!stamp) throw new Error('The stack carries no seed stamp: run tools/visual-stack.sh seed.')
    if (stamp.id !== seedId()) throw new Error(`The stack was seeded by another harness version (${stamp.id}, this tree ${seedId()}): run tools/visual-stack.sh seed.`)
    const listed = await session.get('/api/devices/sources')
    if (!listed.ok()) throw new Error(`list physical devices: ${listed.status()}`)
    const rows = (await listed.json()) as PhysicalRow[]
    const devices: StackWorld['devices'] = {}
    for (const id of deviceIds) {
      const row = rows.find((r) => r.externalId === id)
      if (!row) throw new Error(`The stack has no device ${id}: run tools/visual-stack.sh seed.`)
      devices[id] = { logicalId: row.logicalDeviceId, sourceId: row.deviceSourceId, name: row.displayName }
    }
    return { devices, seed: stamp }
  } finally {
    await session.dispose()
  }
}
