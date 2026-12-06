import { randomUUID } from 'node:crypto'
import { type APIRequestContext } from '@playwright/test'
import { createRole, createUser, json, resetDatabase as apiResetDatabase } from './api'
import { ensureVirtualDevicesPlugin } from './virtual-devices'

export interface SeededData {
  admin: { id: string; userName: string; displayName: string }
  alice: { id: string; userName: string; displayName: string; roleId: string }
  bob: { id: string; userName: string; displayName: string; roleId: string }
  rooms: Array<{ id: string; name: string }>
  devices: Array<{
    id: string
    friendlyName: string
    deviceType: string
    roomId: string | null
    sourceId: string
  }>
  scenes: Array<{ id: string; name: string }>
  dashboards: Array<{ id: string; name: string }>
}

export async function resetDatabase(
  api: APIRequestContext,
  options: { reauthenticate?: boolean; skipAdminOnboarding?: boolean; scope?: 'domain' | 'all'; awaitFreshSession?: boolean } = {},
) {
  const response = await apiResetDatabase(api, options)

  if ((options.reauthenticate ?? true) && options.scope !== 'all') {
    await ensureVirtualDevicesPlugin(api, { awaitFreshSession: options.awaitFreshSession })
  }

  return response
}

export async function seedTestData(api: APIRequestContext, suffix: string): Promise<SeededData> {
  await resetDatabase(api)

  const viewerRole = await createRole(api, `E2E Viewer ${suffix}`, ['devices.view', 'dashboards.view'])
  const automationEditorRole = await createRole(api, `E2E Automation Editor ${suffix}`, [
    'devices.view',
    'automations.manage',
  ])

  const admin = { id: 'admin-default', userName: 'admin', displayName: 'Administrator' }
  const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `Alice-${suffix}!`, [viewerRole.id])
  const bob = await createUser(api, `bob-${suffix}`, `Bob ${suffix}`, `Bob-${suffix}!`, [automationEditorRole.id])

  const rooms = await seedRooms(api, suffix)
  const devices = await seedDevices(api, suffix, rooms)
  const scenes = await seedScenes(api, suffix, devices)
  const dashboards = await seedDashboards(api, suffix, devices)

  return {
    admin,
    alice: { ...alice, roleId: viewerRole.id },
    bob: { ...bob, roleId: automationEditorRole.id },
    rooms,
    devices,
    scenes,
    dashboards,
  }
}

async function seedRooms(api: APIRequestContext, suffix: string) {
  const roomNames = ['Living Room', 'Bedroom', 'Kitchen']
  const rooms: Array<{ id: string; name: string }> = []

  for (let i = 0; i < roomNames.length; i++) {
    const room = await json<{ id: string }>(
      await api.post('/api/rooms', {
        data: {
          name: `${roomNames[i]} ${suffix}`,
          sortOrder: i * 100,
          icon: null,
        },
      }),
      `create room ${roomNames[i]}`,
    )
    rooms.push({ id: room.id, name: `${roomNames[i]} ${suffix}` })
  }

  return rooms
}

async function seedDevices(api: APIRequestContext, suffix: string, rooms: Array<{ id: string; name: string }>) {
  const deviceTypes = ['Light', 'Switch', 'Climate', 'Cover', 'Lock', 'Fan']
  const devices: Array<{
    id: string
    friendlyName: string
    deviceType: string
    roomId: string | null
    sourceId: string
  }> = []

  for (const deviceType of deviceTypes) {
    for (let i = 0; i < 5; i++) {
      const sourceId = `e2e-${deviceType.toLowerCase()}-${i}-${suffix}`
      const friendlyName = `${deviceType} ${i} ${suffix}`
      const roomId = rooms[i % rooms.length]?.id ?? null

      const device = await json<{ id: string }>(
        await api.post('/api/test/devices/seed', {
          data: {
            sourceId,
            friendlyName,
            deviceType,
            roomId,
          },
        }),
        `create ${deviceType} device ${i}`,
      )

      devices.push({
        id: device.id,
        friendlyName,
        deviceType,
        roomId,
        sourceId,
      })
    }
  }

  return devices
}

async function seedScenes(
  api: APIRequestContext,
  suffix: string,
  devices: Array<{ id: string; friendlyName: string; deviceType: string; sourceId: string }>,
) {
  const scenes: Array<{ id: string; name: string }> = []

  const lights = devices.filter((d) => d.deviceType === 'Light')
  const switches = devices.filter((d) => d.deviceType === 'Switch')

  if (lights.length > 0 && switches.length > 0) {
    const scene1 = await json<{ id: string }>(
      await api.post('/api/scenes', {
        data: {
          name: `Evening Mode ${suffix}`,
          description: 'E2E seeded scene',
          icon: null,
          color: null,
          isEnabled: true,
          actions: [
            { deviceId: lights[0].id, capabilityKey: 'state', targetValueJson: '"ON"' },
            { deviceId: lights[0].id, capabilityKey: 'brightness', targetValueJson: '30' },
          ],
        },
      }),
      `create scene Evening Mode`,
    )
    scenes.push({ id: scene1.id, name: `Evening Mode ${suffix}` })
  }

  if (switches.length > 0) {
    const scene2 = await json<{ id: string }>(
      await api.post('/api/scenes', {
        data: {
          name: `All Off ${suffix}`,
          description: 'E2E seeded scene',
          icon: null,
          color: null,
          isEnabled: true,
          actions: [{ deviceId: switches[0].id, capabilityKey: 'state', targetValueJson: '"OFF"' }],
        },
      }),
      `create scene All Off`,
    )
    scenes.push({ id: scene2.id, name: `All Off ${suffix}` })
  }

  return scenes
}

async function seedDashboards(
  api: APIRequestContext,
  suffix: string,
  devices: Array<{ id: string; friendlyName: string; deviceType: string }>,
) {
  const dashboards: Array<{ id: string; name: string }> = []

  if (devices.length > 0) {
    const dashboard = await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `E2E Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'columns',
              sizes: [50, 50],
              children: [
                {
                  id: randomUUID(),
                  layout: 'leaf',
                  sizes: [],
                  children: [],
                  widgets: [
                    { id: randomUUID(), type: 'device', label: null, deviceId: devices[0].id, hiddenCapabilities: [] },
                  ],
                },
                {
                  id: randomUUID(),
                  layout: 'leaf',
                  sizes: [],
                  children: [],
                  widgets: [
                    { id: randomUUID(), type: 'text', label: 'Test', content: 'E2E Dashboard Widget', fontSize: 'medium', fontStyle: 'normal' },
                  ],
                },
              ],
              widgets: [],
            },
          }),
        },
      }),
      `create dashboard`,
    )
    dashboards.push({ id: dashboard.id, name: `E2E Dashboard ${suffix}` })
  }

  return dashboards
}
