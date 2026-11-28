import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginAsAdmin, expectVirtualDeviceState } from '../support/functional-fixtures'
import { resetDatabase } from '../support/seed'
import { buildAndPublishSetPropertyWorkflow } from '../support/workflow-build'

interface AutomationResponse {
  id: string
}

interface GeofenceResponse {
  id: string
}

const GEOFENCE_LAT = 52.2297
const GEOFENCE_LON = 21.0122
const OUTSIDE_LAT = 52.0
const OUTSIDE_LON = 21.0

test.describe('Workflow trigger pipeline · GeofenceEnter', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('crossing into a geofence fires the bound workflow; the outside baseline does not', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-geo`
    const targetLightName = `Geofence Target ${suffix}`
    const targetSourceId = `e2e-geo-target-${suffix}`
    const workflowName = `Geofence Workflow ${suffix}`
    const automationName = `Geofence Automation ${suffix}`
    const geofenceName = `Home Zone ${suffix}`

    try {
      await resetVirtualDevices(virtual)
      await createVirtualLight(virtual, targetSourceId, targetLightName)
      const pluginInstanceId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginInstanceId)
      await waitForDeviceBySourceId(api, targetSourceId)

      const workflowId = await buildAndPublishSetPropertyWorkflow(page, api, {
        workflowName,
        deviceFriendlyName: targetLightName,
      })

      const geofence = await json<GeofenceResponse>(
        await api.post('/api/geofences', {
          data: {
            Name: geofenceName,
            Latitude: GEOFENCE_LAT,
            Longitude: GEOFENCE_LON,
            RadiusMeters: 100,
          },
        }),
        'create geofence',
      )
      expect(geofence.id).toBeTruthy()

      const automation = await json<AutomationResponse>(
        await api.post('/api/automations', {
          data: {
            Name: automationName,
            WorkflowId: workflowId,
            Triggers: [
              {
                TriggerTypeId: 'GeofenceEnter',
                ConfigurationJson: JSON.stringify({ geofenceId: geofence.id }),
              },
            ],
          },
        }),
        'create geofence automation',
      )
      expect(automation.id).toBeTruthy()

      const reportLocation = async (latitude: number, longitude: number, label: string) => {
        const response = await api.post('/api/locations/me', {
          data: {
            Latitude: latitude,
            Longitude: longitude,
            Altitude: null,
            Accuracy: 10,
            Speed: null,
            Heading: null,
            RecordedAtUtc: new Date().toISOString(),
          },
        })
        expect(response.ok(), `${label} location HTTP: ${response.status()}`).toBeTruthy()
      }

      const deadline = Date.now() + 120_000
      let fired = false
      while (!fired && Date.now() < deadline) {
        await patchVirtualState(virtual, targetSourceId, { on: 'INIT' })
        await expectVirtualDeviceState(virtual, targetSourceId, { on: 'INIT' })

        await reportLocation(OUTSIDE_LAT, OUTSIDE_LON, 'outside')

        await page.waitForTimeout(1_500)
        const afterOutside = await virtual.get(`/api/devices/${targetSourceId}`)
        expect(afterOutside.ok()).toBeTruthy()
        expect(
          ((await afterOutside.json()) as { state: { on?: unknown } }).state.on,
          'reporting a location OUTSIDE the geofence must NOT fire the enter trigger',
        ).toBe('INIT')

        await reportLocation(GEOFENCE_LAT, GEOFENCE_LON, 'inside')
        fired = await expectVirtualDeviceState(virtual, targetSourceId, { on: true }, 12_000)
          .then(() => true)
          .catch(() => false)
      }
      expect(fired, 'crossing into the geofence never fired the bound workflow').toBe(true)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
