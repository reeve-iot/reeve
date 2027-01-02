import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { RUN_ID } from './support/env'
import {
  createAutomation,
  createExecutableWorkflow,
  createRole,
  createScene,
  createUser,
  expectStatus,
  json,
  newApiContext,
  newVirtualDevicesContext,
} from './support/api'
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

const VIEWER_PERMISSIONS = [
  'devices.view',
  'rooms.view',
  'rooms.manage',
  'scenes.control',
  'helpers.manage',
  'dashboards.view',
  'integrations.view',
]

async function createViewer(api: APIRequestContext, suffix: string) {
  const role = await createRole(api, `E2E Watcher ${suffix}`, VIEWER_PERMISSIONS)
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

async function openWatched(page: Page, path: string, readPath: string) {
  const answered = page.waitForResponse(
    (response) => response.ok() && response.request().method() === 'GET' && new URL(response.url()).pathname === readPath,
  )
  await page.goto(path, { waitUntil: 'domcontentloaded' })
  await answered
  await waitForSignalR(page)
}

async function watchSharedDashboard(writer: Page, watcher: Page, suffix: string) {
  const name = `E2E Watched Dashboard ${suffix}`
  const renamed = `E2E Renamed Dashboard ${suffix}`
  const definitionJson = JSON.stringify({
    version: 1,
    rootContainer: { id: randomUUID(), layout: 'leaf', sizes: [], children: [], widgets: [] },
  })

  await openWatched(watcher, '/app/dashboard', '/api/dashboards/shared')
  await watcher.getByRole('button', { name: 'Browse shared dashboards' }).click()
  const browser = watcher.getByRole('dialog', { name: 'Browse shared dashboards' })
  await expect(browser).toBeVisible()

  const dashboard = await json<{ id: string }>(
    await writer.request.post('/api/dashboards/shared', { data: { name, definitionJson } }),
    `create shared dashboard ${name}`,
  )
  await expect(browser.getByText(name, { exact: true })).toBeVisible()

  await json(
    await writer.request.put(`/api/dashboards/shared/${dashboard.id}`, { data: { name: renamed, definitionJson } }),
    `rename shared dashboard ${name}`,
  )
  await expect(browser.getByText(renamed, { exact: true })).toBeVisible()
}

async function watchAutomation(writer: Page, sameUser: Page, deviceId: string, suffix: string) {
  const name = `E2E Watched Automation ${suffix}`

  await openWatched(sameUser, '/app/automations', '/api/automations')
  const workflow = await createExecutableWorkflow(writer.request, `E2E Watched Workflow ${suffix}`)
  await createAutomation(writer.request, name, 'Created in another session of the same user', workflow.id, [
    {
      triggerTypeId: 'StateChange',
      configurationJson: JSON.stringify({ deviceId, canonicalCapabilityKey: 'light.isOn', toValue: 'true' }),
    },
  ])
  await expect(sameUser.getByTestId('automation-card').filter({ hasText: name })).toBeVisible()
}

async function watchPluginInstance(writer: Page, watcher: Page, instanceId: string) {
  const instances = await json<Array<{ id: string; displayName: string }>>(
    await writer.request.get('/api/plugins/instances'),
    'get plugin instances',
  )
  const displayName = instances.find((instance) => instance.id === instanceId)?.displayName
  const card = watcher.getByRole('group', { name: `Plugin instance ${displayName}` })
  const setEnabled = async (isEnabled: boolean) =>
    expectStatus(
      await writer.request.put(`/api/plugins/instances/${instanceId}/enabled`, { data: { isEnabled } }),
      200,
      `set the plugin instance enabled to ${isEnabled}`,
    )

  await openWatched(watcher, '/app/admin/plugins', '/api/plugins/instances')
  await expect(card.getByText('Enabled', { exact: true })).toBeVisible()
  await setEnabled(false)
  await expect(card.getByText('Disabled', { exact: true })).toBeVisible()
  await setEnabled(true)
  await expect(card.getByText('Enabled', { exact: true })).toBeVisible()
}

test.describe.serial('UI shows what another user changes', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run UI E2E tests.')

  test('updates open pages without a reload and names no hidden device', async ({ browser }, testInfo) => {
    test.setTimeout(420_000)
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
    const sameUserContext = await browser.newContext()
    const sameUser = await sameUserContext.newPage()

    await loginThroughUi(writer)
    await loginThroughUi(watcher, viewer.userName, viewer.password)
    await loginThroughUi(sameUser)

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

    await openWatched(watcher, '/app/scenes', '/api/scenes')
    await expect(watcher.getByRole('heading', { level: 1, name: 'Scenes' })).toBeVisible()
    await createScene(writer.request, sceneName, 'Created while another user watches', [
      { deviceId: shown.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) },
    ])
    await expect(watcher.getByText(sceneName, { exact: true }).first()).toBeVisible()

    await openWatched(watcher, '/app/settings/helpers', '/api/helpers')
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

    await watchSharedDashboard(writer, watcher, suffix)
    await watchAutomation(writer, sameUser, shown.id, suffix)
    const simulatorInstanceId = await ensureVirtualDevicesPlugin(api)
    await watchPluginInstance(writer, watcher, simulatorInstanceId)

    await watch('/app/logical-devices')
    const watchedDevice = watcher.getByText(renamedDevice, { exact: true })
    const setShownAccess = async (mode: 'Hidden' | null) =>
      expectStatus(
        await api.put(`/api/admin/users/${viewer.id}/device-access/${shown.id}`, { data: { mode } }),
        200,
        `set the watched light access of the viewer to ${mode ?? 'the role default'}`,
      )
    await expect(watchedDevice.first()).toBeVisible()
    await setShownAccess('Hidden')
    await expect(watchedDevice).toHaveCount(0)
    await setShownAccess(null)
    await expect(watchedDevice.first()).toBeVisible()

    expect(received.filter((change) => change.ids?.includes(hidden.id))).toEqual([])

    await writerContext.close()
    await viewerContext.close()
    await sameUserContext.close()
    await virtual.dispose()
    await api.dispose()
  })
})
