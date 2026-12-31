import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { getDevice, json, newApiContext, requirePluginType } from '../support/api'
import { publishMqttMessage, publishDeviceOnline, waitForMqttMessage } from '../support/mqtt'
import { loginThroughUi, gotoPhysicalDeviceInventory } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface DeviceSummary {
  id: string
  sourceId: string
  friendlyName: string
}

test.describe('Suite 1: MQTT Device Control Roundtrip', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run MQTT control E2E tests.')

  test('@smoke: UI switch command roundtrips through API and MQTT into backend state', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-mqtt-ctrl-${Date.now()}`
    const sourceId = `ha-switch-${suffix}`
    const friendlyName = `HA Switch ${suffix}`
    const discoveryPrefix = `homeassistant-${suffix}`
    const commandTopic = `home/${sourceId}/set`
    const stateTopic = `home/${sourceId}/state`
    const availabilityTopic = `home/${sourceId}/availability`

    try {
      await resetDatabase(api)
      await requirePluginType(api, 'ha-mqtt-discovery')
      await ensurePluginInstance(api, 'ha-mqtt-discovery', `E2E HA Discovery ${suffix}`, {
        Host: mqttHostForBackend(),
        Port: mqttPortForBackend(),
        DiscoveryPrefix: discoveryPrefix,
        ClientId: `reeve-ha-e2e-${suffix}`,
        Username: mqttUsername(),
        Password: mqttPassword(),
      })

      await publishMqttMessage(
        `${discoveryPrefix}/switch/${sourceId}/config`,
        JSON.stringify({
          name: friendlyName,
          unique_id: sourceId,
          state_topic: stateTopic,
          command_topic: commandTopic,
          availability_topic: availabilityTopic,
          payload_on: 'ON',
          payload_off: 'OFF',
          device: {
            identifiers: [sourceId],
            name: friendlyName,
            manufacturer: 'E2E Test',
            model: 'switch',
          },
        }),
      )
      await publishDeviceOnline(availabilityTopic)
      await publishMqttMessage(stateTopic, 'OFF', true)

      const device = await waitForDiscoveredDevice(api, sourceId)
      await expect.poll(async () => {
        const current = await getDevice(api, device.id)
        return String(current.state?.state ?? '').toUpperCase()
      }, { timeout: 15_000 }).toBe('OFF')

      await loginThroughUi(page)
      await gotoPhysicalDeviceInventory(page)
      const deviceCard = page.getByTestId('physical-device-card').filter({ hasText: friendlyName })
      await expect(deviceCard).toBeVisible()
      await deviceCard.getByRole('link', { name: `Open ${friendlyName} detail` }).click()
      await expect(page.getByRole('heading', { name: friendlyName })).toBeVisible()

      const mqttCommandPromise = waitForMqttMessage(commandTopic, {
        timeoutMs: 15_000,
        predicate: payload => payload.trim() === 'ON',
      })

      const toggleCommand = page.waitForResponse(
        (resp) =>
          /\/api\/devices\/sources\/[^/]+\/canonical-commands(\/by-value)?$/.test(resp.url()) &&
          resp.request().method() === 'POST' &&
          resp.ok(),
        { timeout: 15_000 },
      )

      await page.getByTestId('device-toggle-switch').first().click()
      const { commandLogId } = (await (await toggleCommand).json()) as { commandLogId: string }
      const mqttCommandPayload = await mqttCommandPromise
      expect(mqttCommandPayload.trim()).toBe('ON')

      const me = await json<{ displayName: string }>(await api.get('/api/auth/me'), 'get the signed-in user')
      const detail = await json<{ recentCommands: Array<{ id: string; status: string; requestedBy: string | null }> }>(
        await api.get(`/api/devices/${device.id}`),
        'get the device detail',
      )
      expect(detail.recentCommands, `command ${commandLogId} of device ${device.id}`).toContainEqual(
        expect.objectContaining({ id: commandLogId, status: 'Accepted', requestedBy: me.displayName }),
      )

      await publishMqttMessage(stateTopic, 'ON', true)
      await expect.poll(async () => {
        const current = await getDevice(api, device.id)
        return String(current.state?.state ?? '').toUpperCase()
      }, { timeout: 15_000 }).toBe('ON')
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
    if (!response.ok()) {
      return null
    }

    const devices = await response.json() as DeviceSummary[]
    return devices.find((device) => device.sourceId === sourceId) ?? null
  }, { timeout: 20_000 }).not.toBeNull()

  const response = await api.get('/api/devices')
  await expect(response, 'get devices after discovery').toBeOK()
  const devices = await response.json() as DeviceSummary[]
  const device = devices.find((entry) => entry.sourceId === sourceId)
  if (!device) {
    throw new Error(`Device with sourceId "${sourceId}" was not discovered.`)
  }

  return device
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
