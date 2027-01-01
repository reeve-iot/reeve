import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createRole, createScene, createUser, expectStatus, json, newApiContext, newVirtualDevicesContext } from './support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { gotoLogicalDeviceDetail, loginThroughUi, waitForSignalR } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

interface ChangedFrame {
  kind: string
  ids?: string[] | null
}

const FRAME_END = '\u001e'

function collectChangedFrames(page: Page): ChangedFrame[] {
  const changes: ChangedFrame[] = []
  page.on('websocket', (socket) => {
    socket.on('framereceived', ({ payload }) => {
      for (const record of String(payload).split(FRAME_END).filter(Boolean)) {
        const message = JSON.parse(record) as { target?: string; arguments?: ChangedFrame[] }
        if (message.target === 'changed') changes.push(...(message.arguments ?? []))
      }
    })
  })
  return changes
}

async function createViewer(api: APIRequestContext, suffix: string) {
  const role = await createRole(api, `E2E Watcher ${suffix}`, [
    'devices.view',
    'rooms.view',
    'rooms.manage',
    'scenes.control',
    'helpers.manage',
  ])
  const userName = `e2e-watcher-${suffix}`
  const password = `E2E-watch-${suffix}!`
  const user = await createUser(api, userName, `E2E Watcher ${suffix}`, password, [role.id])
  return { id: user.id, userName, password }
}

async function discoverLights(api: APIRequestContext, virtual: APIRequestContext, lights: Array<{ sourceId: string; name: string }>) {
  await resetVirtualDevices(virtual)
  for (const light of lights) {
    await createVirtualLight(virtual, light.sourceId, light.name)
  }
  const pluginId = await ensureVirtualDevicesPlugin(api)
  await resyncVirtualDevices(api, pluginId)
  return Promise.all(lights.map((light) => waitForDeviceBySourceId(api, light.sourceId)))
}

test.describe.serial('UI shows what another user changes', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run UI E2E tests.')

  test('updates open pages without a reload and names no hidden device', async ({ browser }, testInfo) => {
    test.setTimeout(300_000)
    const api = await newApiContext()
    const virtual = await newVirtualDevicesContext()
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const deviceName = `E2E Watched Light ${suffix}`
    const renamedDevice = `E2E Renamed Light ${suffix}`
    const roomName = `E2E Watched Room ${suffix}`
    const renamedRoom = `E2E Renamed Room ${suffix}`
    const sceneName = `E2E Watched Scene ${suffix}`
    const helperName = `watched_${suffix}`.replace(/-/g, '_').slice(0, 64)
    const helperDisplayName = `E2E Watched Helper ${suffix}`

    const [shown, hidden] = await discoverLights(api, virtual, [
      { sourceId: `e2e-watched-light-${suffix}`, name: deviceName },
      { sourceId: `e2e-hidden-light-${suffix}`, name: `E2E Hidden Light ${suffix}` },
    ])
    await json(await api.post('/api/rooms', { data: { name: roomName, sortOrder: 0, icon: null } }), `create room ${roomName}`)
    const viewer = await createViewer(api, suffix)
    await expectStatus(
      await api.put(`/api/admin/users/${viewer.id}/device-access/${hidden.id}`, { data: { mode: 'Hidden' } }),
      200,
      'hide the second light from the viewer',
    )

    const writerContext = await browser.newContext()
    const viewerContext = await browser.newContext()
    const writer = await writerContext.newPage()
    const watcher = await viewerContext.newPage()
    const received = collectChangedFrames(watcher)

    await loginThroughUi(writer)
    await loginThroughUi(watcher, viewer.userName, viewer.password)

    const watch = async (path: string) => {
      await watcher.goto(path, { waitUntil: 'domcontentloaded' })
      await waitForSignalR(watcher)
    }

    await watch('/app/logical-devices')
    await expect(watcher.getByText(deviceName, { exact: true }).first()).toBeVisible()
    await expectStatus(
      await writer.request.put(`/api/logical-devices/${hidden.id}/name`, { data: { friendlyName: `E2E Still Hidden ${suffix}` } }),
      204,
      'rename the hidden light',
    )
    await gotoLogicalDeviceDetail(writer, shown.id)
    await writer.getByTestId('device-rename-button').click()
    const renameDialog = writer.getByRole('dialog', { name: 'Rename logical device' })
    await renameDialog.getByLabel('Friendly name').fill(renamedDevice)
    await renameDialog.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(watcher.getByText(renamedDevice, { exact: true }).first()).toBeVisible()

    await expect.poll(() => received.some((change) => change.kind === 'Device' && change.ids?.includes(shown.id))).toBe(true)
    expect(received.filter((change) => change.ids?.includes(hidden.id))).toEqual([])

    await watch('/app/admin/household')
    await expect(watcher.getByText(roomName, { exact: true }).first()).toBeVisible()
    await writer.goto('/app/admin/household', { waitUntil: 'domcontentloaded' })
    await writer.getByRole('button', { name: `Rename ${roomName}` }).click()
    await writer.getByLabel(`New name for ${roomName}`).fill(renamedRoom)
    await writer.getByRole('button', { name: `Save name of ${roomName}` }).click()
    await expect(watcher.getByText(renamedRoom, { exact: true }).first()).toBeVisible()

    await watch('/app/scenes')
    await expect(watcher.getByRole('heading', { level: 1, name: 'Scenes' })).toBeVisible()
    await createScene(writer.request, sceneName, 'Created while another user watches', [
      { deviceId: shown.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) },
    ])
    await expect(watcher.getByText(sceneName, { exact: true }).first()).toBeVisible()

    await watch('/app/settings/helpers')
    await expect(watcher.getByRole('heading', { level: 1, name: 'Helpers' })).toBeVisible()
    await json(
      await writer.request.post('/api/helpers', {
        data: {
          type: 'Boolean',
          name: helperName,
          displayName: helperDisplayName,
          valueJson: 'false',
          configJson: '{}',
          attachedToLogicalDeviceId: null,
        },
      }),
      `create helper ${helperName}`,
    )
    await expect(watcher.getByText(helperDisplayName, { exact: true }).first()).toBeVisible()

    expect(received.filter((change) => change.ids?.includes(hidden.id))).toEqual([])

    await writerContext.close()
    await viewerContext.close()
    await virtual.dispose()
    await api.dispose()
  })
})
