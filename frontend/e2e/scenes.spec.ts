import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createScene, json, newApiContext, newVirtualDevicesContext, waitFor } from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { loginThroughUi } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Scenes', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run scene E2E tests.')

  test('Capture current device state to scene', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scenes`

    try {
      await resetDatabase(api)

      await resetVirtualDevices(virtual)
      const sourceId = `e2e-capture-light-${suffix}`
      await createVirtualLight(virtual, sourceId, `Capture Light ${suffix}`)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      const device = await waitForDeviceBySourceId(api, sourceId)

      await loginThroughUi(page)
      await page.getByRole('link', { name: 'Scenes' }).click()
      await page.getByRole('button', { name: 'New Scene' }).click()

      await page.getByRole('heading', { name: 'Create scene' }).waitFor()
      await page.getByLabel('Name').fill(`Captured Scene ${suffix}`)
      await page.getByLabel('Description').fill('E2E captured scene')
      await page.getByRole('button', { name: 'Capture' }).click()

      const captureDialog = page.getByRole('dialog', { name: 'Capture current state' })
      await expect(captureDialog.getByText(`Capture Light ${suffix}`)).toBeVisible()
      await captureDialog.getByRole('checkbox', { name: new RegExp(`Capture Light ${suffix}`) }).check()
      await captureDialog.getByRole('button', { name: 'Capture state' }).click()
      await expect(page.getByRole('textbox', { name: 'Value' })).toHaveValue('50')

      await page.getByRole('button', { name: 'Create scene' }).click()
      await expect(page.getByText('Scene created successfully')).toBeVisible()

      const scenes = await json<Array<{ id: string; name: string }>>(await api.get('/api/scenes'), 'list scenes')
      const created = scenes.find((scene) => scene.name === `Captured Scene ${suffix}`)
      expect(created).toBeTruthy()

      const scene = await json<{ actions: Array<{ deviceId: string; capabilityKey: string; targetValueJson: string }> }>(
        await api.get(`/api/scenes/${created!.id}`),
        'get captured scene',
      )
      expect(scene.actions).toEqual(expect.arrayContaining([
        expect.objectContaining({ deviceId: device.id, capabilityKey: 'light.isOn' }),
        expect.objectContaining({ deviceId: device.id, capabilityKey: 'light.brightness' }),
      ]))
      const isOnAction = scene.actions.find((a) => a.capabilityKey === 'light.isOn')
      expect(JSON.parse(isOnAction!.targetValueJson)).toMatchObject({ kind: 'Toggle', boolValue: false })
      const brightnessAction = scene.actions.find((a) => a.capabilityKey === 'light.brightness')
      expect(JSON.parse(brightnessAction!.targetValueJson)).toMatchObject({ kind: 'Number', numberValue: 50 })
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('Create scene with manual device state actions through the UI', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scenes`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-manual-scene-light-${suffix}`
    const friendlyName = `Scene Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Scenes' }).click()
    await page.getByRole('button', { name: 'New Scene' }).click()

    await page.getByRole('heading', { name: 'Create scene' }).waitFor()
    const sceneName = `Manual Scene ${suffix}`
    await page.getByLabel('Name').fill(sceneName)
    await page.getByLabel('Description').fill('E2E manually created scene')

    await page.getByRole('button', { name: 'Add action' }).click()

    const actionRow = page.locator('.MuiBox-root').filter({ has: page.locator('[role="combobox"]') }).first()
    const deviceField = actionRow.locator('[role="combobox"]').nth(0)
    await deviceField.click()
    await page.getByRole('option', { name: friendlyName }).first().click()

    await actionRow.getByLabel('Capability').click()
    await page.getByRole('option', { name: 'Is on' }).click()

    await actionRow.getByLabel('Value').click()
    await page.getByRole('option', { name: 'On' }).click()

    await page.getByRole('button', { name: 'Create scene' }).click()
    await expect(page.getByText('Scene created successfully')).toBeVisible({ timeout: 10_000 })

    await expect(page.getByRole('heading', { name: sceneName })).toBeVisible()

    const scenes = await json<Array<{ id: string; name: string }>>(
      await api.get('/api/scenes'),
      'list scenes',
    )
    const created = scenes.find((scene) => scene.name === sceneName)
    expect(created, `scene "${sceneName}" should be persisted`).toBeDefined()

    const detail = await json<{ actions: Array<{ deviceId: string; capabilityKey: string; targetValueJson: string }> }>(
      await api.get(`/api/scenes/${created!.id}`),
      'get created scene',
    )
    expect(detail.actions).toHaveLength(1)
    expect(detail.actions[0]).toMatchObject({ deviceId: device.id, capabilityKey: 'light.isOn' })
    expect(JSON.parse(detail.actions[0].targetValueJson)).toMatchObject({ kind: 'Toggle', boolValue: true })

    await virtual.dispose()
    await api.dispose()
  })

  test('Activate scene from UI and verify device state updates @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scenes`
    await resetDatabase(api, { awaitFreshSession: true })

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-activate-scene-light-${suffix}`
    await createVirtualLight(virtual, sourceId, `Activate Scene Light ${suffix}`)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await createScene(api, `Activate Scene ${suffix}`, 'E2E scene for activation testing', [
      { deviceId: device.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) },
      { deviceId: device.id, capabilityKey: 'light.brightness', targetValueJson: JSON.stringify({ key: 'light.brightness', kind: 2, numberValue: 100 }) },
    ])

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Scenes' }).click()
    await expect(page.getByRole('heading', { name: `Activate Scene ${suffix}` })).toBeVisible()

    const activateButton = page.getByRole('button', { name: `Activate Activate Scene ${suffix}` })
    await activateButton.click()

    await expect(page.getByText('Scene activated successfully')).toBeVisible({ timeout: 5000 })
    await waitFor('activated virtual light state', async () => {
      const response = await virtual.get(`/api/devices/${sourceId}`)
      if (!response.ok()) return null
      const virtualDevice = await response.json() as { state?: Record<string, unknown> }
      return virtualDevice.state?.on === true && virtualDevice.state?.brightness === 100
    })

    await virtual.dispose()
    await api.dispose()
  })

  test('Delete scene', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scenes`
    await resetDatabase(api)

    await createScene(api, `Delete Scene ${suffix}`, 'Scene to be deleted', [])

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Scenes' }).click()
    await expect(page.getByRole('heading', { name: `Delete Scene ${suffix}` })).toBeVisible()

    const deleteButton = page.getByRole('button', { name: `Delete Delete Scene ${suffix}` })
    await deleteButton.click()
    await page.getByRole('dialog', { name: /delete scene/i }).getByRole('button', { name: 'Delete', exact: true }).click()

    await expect(page.getByText('Scene deleted successfully')).toBeVisible({ timeout: 5000 })
    const scenes = await json<Array<{ name: string }>>(await api.get('/api/scenes'), 'list scenes after delete')
    expect(scenes.some((scene) => scene.name === `Delete Scene ${suffix}`)).toBe(false)

    await api.dispose()
  })
})
