import { expect, test } from '@playwright/test'
import { RUN_ID, ADMIN_PASSWORD } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import { createVirtualLight, createVirtualDevice, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from '../support/virtual-devices'
import { resetDatabase } from '../support/seed'
import { expectVirtualDeviceState } from '../support/functional-fixtures'
import { loginThroughUi } from '../support/ui'

test.describe('Suite 4: Scene Execution', () => {
  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api, { awaitFreshSession: true })
    await api.dispose()
  })

  test('Execute scene "Movie Night" and verify all devices reach target state @replicas', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-scene`

    await resetVirtualDevices(virtual)

    const lightId = `e2e-scene-light-${suffix}`
    const coverId = `e2e-scene-cover-${suffix}`
    const tvId = `e2e-scene-tv-${suffix}`

    await createVirtualLight(virtual, lightId, `Living Room Light ${suffix}`)
    await createVirtualDevice(virtual, coverId, `Window Cover ${suffix}`, 'Cover', { state: 'OPEN', position: 100 })
    await createVirtualDevice(virtual, tvId, `Smart TV ${suffix}`, 'Switch', { state: 'OFF' })

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)

    const light = await waitForDeviceBySourceId(api, lightId)
    const cover = await waitForDeviceBySourceId(api, coverId)
    const tv = await waitForDeviceBySourceId(api, tvId)

    await json<{ id: string }>(
      await api.post('/api/scenes', {
        data: {
          name: `Movie Night ${suffix}`,
          description: 'E2E seeded scene',
          isEnabled: true,
          actions: [
            { deviceId: light.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) },
            { deviceId: light.id, capabilityKey: 'light.brightness', targetValueJson: JSON.stringify({ key: 'light.brightness', kind: 2, numberValue: 10 }) },
            { deviceId: cover.id, capabilityKey: 'cover.position', targetValueJson: JSON.stringify({ key: 'cover.position', kind: 2, numberValue: 0 }) },
            { deviceId: tv.id, capabilityKey: 'switch.channels[0].isOn', targetValueJson: JSON.stringify({ key: 'switch.channels[0].isOn', kind: 0, boolValue: true }) }
          ]
        }
      }),
      'create scene'
    )

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Scenes' }).click()
    await expect(page.getByRole('heading', { name: `Movie Night ${suffix}` })).toBeVisible()

    const sceneCard = page.locator('[class*="card"], [class*="Card"], li, tr').filter({ hasText: `Movie Night ${suffix}` }).first()
    const executeButton = sceneCard.getByRole('button', { name: /activate|run/i }).first()
    if (await executeButton.count() === 0) {
        await page.getByRole('button', { name: /activate|run/i }).first().click()
    } else {
        await executeButton.click()
    }

    await expectVirtualDeviceState(virtual, lightId, { on: true, brightness: 10 })
    await expectVirtualDeviceState(virtual, coverId, { position: 0 })
    await expectVirtualDeviceState(virtual, tvId, { state: 'ON' })

    await virtual.dispose()
    await api.dispose()
  })

  test('Build a canonical scene through the UI editor, activate it, and verify canonical target state @replicas', async ({ page, request: baseRequest }, testInfo) => {
    testInfo.skip(!ADMIN_PASSWORD, 'Set E2E_ADMIN_PASSWORD to run the UI scene-editor round-trip.')

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-canon-scene`

    await resetVirtualDevices(virtual)

    const lightId = `e2e-canon-light-${suffix}`
    const friendlyName = `Canonical Scene Light ${suffix}`
    await createVirtualLight(virtual, lightId, friendlyName)

    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const light = await waitForDeviceBySourceId(api, lightId)

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Scenes' }).click()
    await page.getByRole('button', { name: 'New Scene' }).click()
    await page.getByRole('heading', { name: 'Create scene' }).waitFor()

    const sceneName = `Canonical Scene ${suffix}`
    await page.getByLabel('Name').fill(sceneName)

    await page.getByRole('button', { name: 'Add action' }).click()
    await page.getByRole('combobox', { name: 'Device' }).nth(0).click()
    await page.getByRole('option', { name: friendlyName }).first().click()

    await page.getByRole('combobox', { name: 'Capability' }).nth(0).click()
    await expect(page.getByRole('option', { name: 'Is on' })).toBeVisible()
    await page.getByRole('option', { name: 'Brightness' }).click()

    const valueA = page.getByRole('textbox', { name: 'Value' }).first()
    await valueA.fill('40')

    await page.getByRole('button', { name: 'Add action' }).click()
    await page.getByRole('combobox', { name: 'Device' }).nth(1).click()
    await page.getByRole('option', { name: friendlyName }).first().click()
    await page.getByRole('combobox', { name: 'Capability' }).nth(1).click()
    await page.getByRole('option', { name: 'Is on' }).click()
    await page.getByRole('combobox', { name: 'Value' }).click()
    await page.getByRole('option', { name: 'On' }).click()

    await page.getByRole('button', { name: 'Create scene' }).click()
    await expect(page.getByText('Scene created successfully')).toBeVisible({ timeout: 10_000 })
    await expect(page.getByRole('heading', { name: sceneName })).toBeVisible()

    const scenes = await json<Array<{ id: string; name: string }>>(await api.get('/api/scenes'), 'list scenes')
    const created = scenes.find((s) => s.name === sceneName)
    expect(created, `scene "${sceneName}" should be persisted`).toBeDefined()

    const detail = await json<{ actions: Array<{ deviceId: string; capabilityKey: string; targetValueJson: string }> }>(
      await api.get(`/api/scenes/${created!.id}`),
      'get created scene',
    )
    const byKey = Object.fromEntries(detail.actions.map((a) => [a.capabilityKey, a]))
    expect(byKey['light.brightness']?.deviceId).toBe(light.id)
    expect(JSON.parse(byKey['light.brightness'].targetValueJson)).toMatchObject({ kind: 'Number', numberValue: 40 })
    expect(JSON.parse(byKey['light.isOn'].targetValueJson)).toMatchObject({ kind: 'Toggle', boolValue: true })

    const activateButton = page.getByRole('button', { name: `Activate ${sceneName}` })
    await activateButton.click()
    await expect(page.getByText('Scene activated successfully')).toBeVisible({ timeout: 5000 })

    await expectVirtualDeviceState(virtual, lightId, { on: true, brightness: 40 })

    await virtual.dispose()
    await api.dispose()
  })
})
