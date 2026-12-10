import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createRole, createScene, createUser, getDevice, json, newApiContext, newVirtualDevicesContext } from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { loginThroughUi, signOut, switchToAdvancedView } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Dashboards', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run dashboard E2E tests.')

  test('@smoke: Add device widget to dashboard and toggle device', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dash`
    await resetDatabase(api, { awaitFreshSession: true })

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-dash-light-${suffix}`
    const friendlyName = `Dashboard Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Test Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await switchToAdvancedView(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await expect(page.getByText(`Test Dashboard ${suffix}`)).toBeVisible()
    await page.getByText(`Test Dashboard ${suffix}`).click()

    await page.getByRole('button', { name: 'Edit dashboard' }).click()
    await page.getByRole('button', { name: 'Add widget' }).click()
    await page.getByRole('dialog', { name: 'Add widget' }).getByText(friendlyName).click()

    await expect(page.getByText(friendlyName).first()).toBeVisible()
    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved', { exact: true })).toBeVisible()

    const toggleButton = page.locator('[data-testid="device-toggle-input"]').first()
    await toggleButton.click({ force: true })

    await expect.poll(async () => {
      const updated = await getDevice(api, device.id)
      return updated.state.on
    }, { timeout: 90_000 }).toBe(true)

    await virtual.dispose()
    await api.dispose()
  })

  test('Add multiple widget types to dashboard, persist through reload', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dash`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-widget-light-${suffix}`
    const friendlyName = `Widget Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    await waitForDeviceBySourceId(api, sourceId)

    const dashboard = await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Multi Widget Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await switchToAdvancedView(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await page.getByText(`Multi Widget Dashboard ${suffix}`).click()

    await page.getByRole('button', { name: 'Edit dashboard' }).click()

    const widgetNames = ['Text', 'Clock', 'Image', 'Link']
    for (const widgetName of widgetNames) {
      await page.getByRole('button', { name: 'Add widget' }).click()
      await page.getByRole('dialog', { name: 'Add widget' }).getByText(widgetName, { exact: true }).click()
      await expect(page.getByRole('dialog', { name: 'Add widget' })).not.toBeVisible()
    }

    await expect(page.getByTestId('dashboard-widget-text')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-clock')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-image')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-link')).toHaveCount(1)

    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved', { exact: true })).toBeVisible()

    await page.reload()
    await page.getByText(`Multi Widget Dashboard ${suffix}`).click()
    await expect(page.getByTestId('dashboard-widget-text')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-clock')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-image')).toHaveCount(1)
    await expect(page.getByTestId('dashboard-widget-link')).toHaveCount(1)

    const all = await json<Array<{ id: string; definitionJson: string }>>(
      await api.get('/api/dashboards/personal'),
      'list personal dashboards after save',
    )
    const fetched = all.find((d) => d.id === dashboard.id)
    expect(fetched, 'dashboard should still exist after save').toBeDefined()
    const definition = JSON.parse(fetched!.definitionJson) as {
      rootContainer: { widgets: Array<{ type: string }> }
    }
    const types = definition.rootContainer.widgets.map((w) => w.type).sort()
    expect(types).toEqual(['clock', 'image', 'link', 'text'])

    await virtual.dispose()
    await api.dispose()
  })

  test('Scene widget: activate scene and verify device updates', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dash`
    await resetDatabase(api, { awaitFreshSession: true })

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-scene-light-${suffix}`
    const friendlyName = `Scene Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await createScene(api, `Test Scene ${suffix}`, 'E2E scene', [
      { deviceId: device.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) },
      { deviceId: device.id, capabilityKey: 'light.brightness', targetValueJson: JSON.stringify({ key: 'light.brightness', kind: 2, numberValue: 50 }) },
    ])

    await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Scene Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create dashboard',
    )

    await loginThroughUi(page)
    await switchToAdvancedView(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await expect(page.getByRole('tab', { name: `Scene Dashboard ${suffix}` })).toBeVisible()
    await page.getByRole('tab', { name: `Scene Dashboard ${suffix}` }).click()

    await page.getByRole('button', { name: 'Edit dashboard' }).click()
    await page.getByRole('button', { name: 'Add widget' }).click()
    await page.getByRole('dialog', { name: 'Add widget' }).getByText('Scene', { exact: true }).click()

    const sceneWidget = page.getByTestId('dashboard-widget-scene')
    await sceneWidget.scrollIntoViewIfNeeded()
    const configureButton = page.getByTestId('widget-configure-button').first()
    await expect(configureButton).toBeAttached()
    await configureButton.dispatchEvent('click')

    const configDialog = page.getByRole('dialog', { name: 'Configure widget' })
    await expect(configDialog).toBeVisible({ timeout: 10_000 })
    await configDialog.locator('[role="combobox"]').first().click()
    await page.getByRole('option', { name: `Test Scene ${suffix}` }).click()
    await page.getByRole('button', { name: 'Save changes' }).click()
    await expect(configDialog).not.toBeVisible()

    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved', { exact: true })).toBeVisible()

    const sceneButton = page.getByRole('button', { name: `Test Scene ${suffix}` }).first()
    await sceneButton.click()

    await expect.poll(async () => {
      const updated = await getDevice(api, device.id)
      return updated.state.on
    }, { timeout: 90_000 }).toBe(true)

    await virtual.dispose()
    await api.dispose()
  })

  test('Personal vs shared dashboards: alice creates private, admin publishes shared', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dash`
    await resetDatabase(api)

    const viewerRole = await createRole(api, `Viewer ${suffix}`, ['devices.view', 'dashboards.view', 'dashboards.edit'])
    const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `alice-${suffix}!`, [viewerRole.id])

    await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Admin Personal ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create admin personal',
    )

    await loginThroughUi(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await expect(page.getByText(`Admin Personal ${suffix}`)).toBeVisible()

    await signOut(page)
    await loginThroughUi(page, alice.userName, `alice-${suffix}!`)
    await switchToAdvancedView(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await expect(page.getByText(`Admin Personal ${suffix}`)).toHaveCount(0)

    await page.getByRole('button', { name: 'Create personal dashboard' }).click()
    const dialog = page.getByRole('dialog', { name: 'Create dashboard' })
    await dialog.getByLabel('Dashboard name').fill(`Alice Personal ${suffix}`)
    await dialog.getByRole('button', { name: 'Create' }).click()

    await expect(page.getByText(`Alice Personal ${suffix}`)).toBeVisible()
    await expect(page.getByText(`Admin Personal ${suffix}`)).toHaveCount(0)

    await signOut(page)
    await loginThroughUi(page)

    await json<{ id: string }>(
      await api.post('/api/dashboards/shared', {
        data: {
          name: `Shared Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create shared',
    )

    await page.goto('/app/dashboard')
    const browseShared = page.getByRole('button', { name: 'Browse shared dashboards' })
    if (!(await browseShared.waitFor({ state: 'visible', timeout: 15_000 }).then(() => true).catch(() => false))) {
      await page.reload()
      await expect(browseShared).toBeVisible({ timeout: 15_000 })
    }
    await browseShared.click()
    const sharedDialog = page.getByRole('dialog', { name: 'Browse shared dashboards' })
    await expect(sharedDialog.getByText(`Shared Dashboard ${suffix}`)).toBeVisible()

    await api.dispose()
  })

  test('Dashboard layout: user builds columns + nested rows via UI splits and persists', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-dash`
    await resetDatabase(api)

    const dashboard = await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: `Layout Dashboard ${suffix}`,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: {
              id: randomUUID(),
              layout: 'leaf',
              sizes: [],
              children: [],
              widgets: [],
            },
          }),
        },
      }),
      'create empty layout dashboard',
    )

    await loginThroughUi(page)
    await switchToAdvancedView(page)
    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await page.getByText(`Layout Dashboard ${suffix}`).click()
    await page.getByRole('button', { name: 'Edit dashboard' }).click()

    const verticalSplit = page.getByTestId('container-split-vertical')
    await expect(verticalSplit.first()).toBeAttached()
    await verticalSplit.first().dispatchEvent('click')

    await expect(page.getByRole('button', { name: 'Add widget' })).toHaveCount(2)

    const horizontalSplits = page.getByTestId('container-split-horizontal')
    await expect(horizontalSplits.first()).toBeAttached()
    await horizontalSplits.first().dispatchEvent('click')

    await expect(page.getByRole('button', { name: 'Add widget' })).toHaveCount(3)

    const addButtons = page.getByRole('button', { name: 'Add widget' })
    for (let i = 0; i < 3; i++) {
      await addButtons.nth(i).click()
      await page.getByRole('dialog', { name: 'Add widget' }).getByText('Text', { exact: true }).click()
      await expect(page.getByRole('dialog', { name: 'Add widget' })).not.toBeVisible()
    }

    await expect(page.getByTestId('dashboard-widget-text')).toHaveCount(3)

    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved', { exact: true })).toBeVisible()

    await page.reload()
    await page.getByText(`Layout Dashboard ${suffix}`).click()
    await expect(page.getByTestId('dashboard-widget-text')).toHaveCount(3)

    const all = await json<Array<{ id: string; definitionJson: string }>>(
      await api.get('/api/dashboards/personal'),
      'list personal dashboards after layout save',
    )
    const fetched = all.find((d) => d.id === dashboard.id)
    expect(fetched, 'dashboard should exist after layout save').toBeDefined()
    const definition = JSON.parse(fetched!.definitionJson) as {
      rootContainer: {
        layout: string
        children: Array<{ layout: string; children: Array<{ layout: string; widgets: unknown[] }>; widgets: unknown[] }>
      }
    }
    expect(definition.rootContainer.layout).toBe('columns')
    expect(definition.rootContainer.children).toHaveLength(2)
    expect(definition.rootContainer.children[0].layout).toBe('rows')
    expect(definition.rootContainer.children[0].children).toHaveLength(2)
    expect(definition.rootContainer.children[0].children[0].layout).toBe('leaf')
    expect(definition.rootContainer.children[0].children[0].widgets).toHaveLength(1)
    expect(definition.rootContainer.children[0].children[1].layout).toBe('leaf')
    expect(definition.rootContainer.children[0].children[1].widgets).toHaveLength(1)
    expect(definition.rootContainer.children[1].layout).toBe('leaf')
    expect(definition.rootContainer.children[1].widgets).toHaveLength(1)

    await api.dispose()
  })
})
