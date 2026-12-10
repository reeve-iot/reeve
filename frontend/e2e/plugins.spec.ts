import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { json, newApiContext, requirePluginType } from './support/api'
import { loginThroughUi, gotoPhysicalDeviceInventory } from './support/ui'
import { resetDatabase } from './support/seed'
import { publishDeviceOnline, publishDeviceState, publishHaDiscovery, publishMqttMessage } from './support/mqtt'
import { ensureVirtualDevicesPlugin } from './support/virtual-devices'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Plugins', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run plugin E2E tests.')

  test('List available plugins', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    const types = await json<Array<{ pluginTypeId: string; displayName: string }>>(
      await api.get('/api/plugins/types'),
      'get plugin types',
    )

    expect(types.length).toBeGreaterThan(0)
    expect(types.map((t) => t.pluginTypeId)).toContain('virtual-devices')

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')
    await page.getByRole('tab', { name: 'Available plugins' }).click()

    for (const plugin of types.slice(0, 3)) {
      await expect(page.getByRole('heading', { name: plugin.displayName })).toBeVisible({ timeout: 5000 })
    }

    await api.dispose()
  })

  test('Home Assistant MQTT Discovery', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-plugins`

    try {
      await resetDatabase(api)
      await requirePluginType(api, 'ha-mqtt-discovery')
      await ensurePluginInstance(api, 'ha-mqtt-discovery', `E2E HA Discovery ${suffix}`, {
        Host: mqttHostForBackend(),
        Port: mqttPortForBackend(),
        DiscoveryPrefix: `homeassistant-${suffix}`,
        ClientId: `reeve-ha-e2e-${suffix}`,
        Username: mqttUsername(),
        Password: mqttPassword(),
      })

      const sourceId = `ha-e2e-light-${suffix}`
      const stateTopic = `home/${sourceId}/state`
      await publishHaDiscovery({
        id: sourceId,
        name: `HA Light ${suffix}`,
        discoveryTopic: `homeassistant-${suffix}/light/${sourceId}/config`,
        stateTopic,
        commandTopic: `home/${sourceId}/set`,
      }, 'light')
      await publishDeviceOnline(`home/${sourceId}/availability`)
      await publishDeviceState(stateTopic, { state: 'ON', brightness: 80 })

      await waitForDiscoveredDevice(api, sourceId)

      await loginThroughUi(page)
      await gotoPhysicalDeviceInventory(page)
      await expect(page.getByText(`HA Light ${suffix}`)).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('Zigbee2MQTT integration', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-plugins`

    try {
      await resetDatabase(api)
      await requirePluginType(api, 'zigbee2mqtt')
      const topicPrefix = `zigbee2mqtt-${suffix}`
      await ensurePluginInstance(api, 'zigbee2mqtt', `E2E Zigbee2MQTT ${suffix}`, {
        Host: mqttHostForBackend(),
        Port: mqttPortForBackend(),
        TopicPrefix: topicPrefix,
        ClientId: `reeve-z2m-e2e-${suffix}`,
        Username: mqttUsername(),
        Password: mqttPassword(),
      })

      const sourceId = `0x00158d0000${testInfo.retry}${Date.now().toString().slice(-6)}`
      const friendlyName = `Z2M Switch ${suffix}`
      await publishMqttMessage(`${topicPrefix}/bridge/state`, 'online')
      await publishMqttMessage(`${topicPrefix}/bridge/devices`, JSON.stringify([
        {
          ieee_address: sourceId,
          friendly_name: friendlyName,
          type: 'Router',
          definition: {
            model: 'E2E-SW1',
            vendor: 'E2E',
            exposes: [
              { type: 'binary', name: 'state', property: 'state', access: 7, value_on: 'ON', value_off: 'OFF' },
            ],
          },
        },
      ]))
      await publishMqttMessage(`${topicPrefix}/${friendlyName}/availability`, 'online')
      await publishMqttMessage(`${topicPrefix}/${friendlyName}`, JSON.stringify({ state: 'ON' }))

      await waitForDiscoveredDevice(api, sourceId)

      await loginThroughUi(page)
      await page.goto('/app/admin/plugins')
      await page.getByRole('tab', { name: 'Instances' }).click()
      await expect(page.getByText(`E2E Zigbee2MQTT ${suffix}`)).toBeVisible()

      await gotoPhysicalDeviceInventory(page)
      await expect(page.getByRole('link').filter({ hasText: sourceId })).toBeVisible()
    } finally {
      await api.dispose()
    }
  })

  test('Enable/disable plugin instance', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    const pluginId = await ensureVirtualDevicesPlugin(api)
    const instances = await json<Array<{ id: string; displayName: string; isEnabled: boolean }>>(
      await api.get('/api/plugins/instances'),
      'get plugin instances',
    )
    const firstInstance = instances.find((instance) => instance.id === pluginId) ?? instances[0]

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')
    await page.getByRole('tab', { name: 'Instances' }).click()

    const instance = page.getByRole('group', { name: `Plugin instance ${firstInstance.displayName}` })
    await expect(instance).toBeVisible()
    const toggle = instance.getByRole('switch')
    await expect(toggle).toBeVisible()

    const wasEnabled = firstInstance.isEnabled
    await toggle.click()
    if (wasEnabled) {
      const confirm = page.getByTestId('plugin-disable-confirm')
      await expect(confirm).toBeVisible()
      await confirm.getByRole('button', { name: 'Disable' }).click()
    }

    await expect.poll(async () => {
      const updated = await json<Array<{ id: string; isEnabled: boolean }>>(
        await api.get('/api/plugins/instances'),
        'get updated instances',
      )
      const updatedInstance = updated.find((inst) => inst.id === firstInstance.id)
      return updatedInstance?.isEnabled
    }).toBe(!wasEnabled)

    await api.dispose()
  })

  test('Plugin configuration UI', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await json(
      await api.post('/api/plugins/instances', {
        data: { pluginTypeId: 'notifications', displayName: 'E2E Notifications', isEnabled: false, config: {} },
      }),
      'create the notifications plugin instance',
    )

    await loginThroughUi(page)
    await page.goto('/app/admin/plugins')
    await page.getByRole('tab', { name: 'Instances' }).click()

    const instance = page.getByRole('group', { name: 'Plugin instance E2E Notifications' })
    await expect(instance).toBeVisible()
    await instance.getByRole('button', { name: 'Edit' }).click()
    await expect(page.getByText('Update E2E Notifications.')).toBeVisible()

    await expect(page.getByLabel('Webhook URL')).toBeVisible()
    await expect(page.getByLabel('SMTP Port')).toBeVisible()
    await expect(page.getByLabel('SMTP Password')).toBeVisible()

    await api.dispose()
  })

  test('bundled plugin shows its access panel with no install prompt', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-fp`
    try {
      await resetDatabase(api)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      expect(pluginId).toBeTruthy()
      expect(suffix).toBeTruthy()

      await loginThroughUi(page)
      await page.goto('/app/admin/plugins')
      await page.getByRole('tab', { name: /Instances/i }).click()

      const accessSummary = page.getByRole('button', { name: 'What this plugin can access' }).first()
      await expect(accessSummary).toBeVisible({ timeout: 10_000 })
      await accessSummary.click()
      await expect(page.getByTestId('plugin-access-panel').first()).toBeVisible({ timeout: 10_000 })
      await expect(page.getByTestId('install-submit')).toHaveCount(0)
    } finally {
      await api.dispose()
    }
  })
})

async function ensurePluginInstance(
  api: Awaited<ReturnType<typeof newApiContext>>,
  pluginTypeId: string,
  displayName: string,
  config: Record<string, string>,
) {
  const instances = await json<Array<{ id: string; pluginTypeId: string; displayName: string }>>(
    await api.get('/api/plugins/instances'),
    'get plugin instances',
  )
  const existing = instances.find((instance) => instance.pluginTypeId === pluginTypeId && instance.displayName === displayName)

  if (existing) {
    await expect(
      await api.put(`/api/plugins/instances/${existing.id}`, {
        data: { displayName, isEnabled: true, config },
      }),
      `update plugin instance ${displayName}`,
    ).toBeOK()
    await api.post(`/api/plugins/instances/${existing.id}/resync`)
    return existing.id
  }

  const created = await json<{ id: string }>(
    await api.post('/api/plugins/instances', {
      data: { pluginTypeId, displayName, isEnabled: true, config },
    }),
    `create plugin instance ${displayName}`,
  )
  await api.post(`/api/plugins/instances/${created.id}/resync`)
  return created.id
}

async function waitForDiscoveredDevice(api: Awaited<ReturnType<typeof newApiContext>>, sourceId: string) {
  await expect.poll(async () => {
    const response = await api.get('/api/devices')
    if (!response.ok()) return false
    const devices = await response.json() as Array<{ sourceId: string }>
    return devices.some((device) => device.sourceId === sourceId)
  }, { timeout: 20_000 }).toBe(true)
}

function mqttHostForBackend() {
  return process.env.E2E_MQTT_HOST_FOR_BACKEND ?? 'mosquitto'
}

function mqttPortForBackend() {
  return process.env.E2E_MQTT_PORT_FOR_BACKEND ?? '1883'
}

function mqttUsername() {
  return process.env.E2E_MQTT_USERNAME ?? 'reeve'
}

function mqttPassword() {
  return process.env.E2E_MQTT_PASSWORD ?? 'reeve'
}
