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

const SUN_ZENITH = 90.833
const DEG2RAD = Math.PI / 180
const RAD2DEG = 180 / Math.PI

const DEFAULT_LAT = 52.2297
const DEFAULT_LON = 21.0122

function calculateSunset(now: Date, latitude: number, longitude: number): Date {
  const year = now.getUTCFullYear()
  const startOfYear = Date.UTC(year, 0, 1)
  const midnight = Date.UTC(year, now.getUTCMonth(), now.getUTCDate())
  const dayOfYear = Math.floor((midnight - startOfYear) / 86_400_000) + 1
  const hour = now.getUTCHours()

  const gamma = ((2 * Math.PI) / 365) * (dayOfYear - 1 + (hour - 12) / 24)

  const eqtime =
    229.18 *
    (0.000075 +
      0.001868 * Math.cos(gamma) -
      0.032077 * Math.sin(gamma) -
      0.014615 * Math.cos(2 * gamma) -
      0.040849 * Math.sin(2 * gamma))

  const decl =
    0.006918 -
    0.399912 * Math.cos(gamma) +
    0.070257 * Math.sin(gamma) -
    0.006758 * Math.cos(2 * gamma) +
    0.000907 * Math.sin(2 * gamma) -
    0.002697 * Math.cos(3 * gamma) +
    0.00148 * Math.sin(3 * gamma)

  const cosHa =
    Math.cos(SUN_ZENITH * DEG2RAD) / (Math.cos(latitude * DEG2RAD) * Math.cos(decl)) -
    Math.tan(latitude * DEG2RAD) * Math.tan(decl)

  if (cosHa > 1 || cosHa < -1) {
    throw new Error(`Sun does not set today at lat=${latitude} — cosHa=${cosHa}`)
  }

  const ha = Math.acos(cosHa) * RAD2DEG
  const sunsetMinutes = 720 - 4 * (longitude - ha) - eqtime
  return new Date(midnight + sunsetMinutes * 60_000)
}

interface AutomationResponse {
  id: string
}

test.describe('Workflow trigger pipeline · Sun', () => {
  test.beforeEach(async ({ page, request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
    await loginAsAdmin(page)
  })

  test('a sunset trigger (offset to fire ~now) runs the bound workflow', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    test.setTimeout(180_000)

    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-sun`
    const targetLightName = `Sun Target ${suffix}`
    const targetSourceId = `e2e-sun-target-${suffix}`
    const workflowName = `Sun Workflow ${suffix}`
    const automationName = `Sun Automation ${suffix}`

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

      await patchVirtualState(virtual, targetSourceId, { on: 'INIT' })
      await expectVirtualDeviceState(virtual, targetSourceId, { on: 'INIT' })

      const locationResponse = await api.put('/api/home/location', {
        data: { latitude: DEFAULT_LAT, longitude: DEFAULT_LON, radiusMeters: 100 },
      })
      await expect(locationResponse, 'set home location').toBeOK()

      const now = new Date()
      const sunsetToday = calculateSunset(now, DEFAULT_LAT, DEFAULT_LON)
      const targetFireMs = now.getTime() + 75_000
      const offsetMinutes = Math.round((targetFireMs - sunsetToday.getTime()) / 60_000)
      const projectedFire = new Date(sunsetToday.getTime() + offsetMinutes * 60_000)
      expect(
        projectedFire.getTime() - now.getTime(),
        `projected sun fire must be in the future (got ${projectedFire.toISOString()}, now ${now.toISOString()})`,
      ).toBeGreaterThan(20_000)

      const automation = await json<AutomationResponse>(
        await api.post('/api/automations', {
          data: {
            Name: automationName,
            WorkflowId: workflowId,
            Triggers: [
              {
                TriggerTypeId: 'Sun',
                ConfigurationJson: JSON.stringify({
                  event: 'Sunset',
                  offsetMinutes,
                }),
              },
            ],
          },
        }),
        'create sun automation',
      )
      expect(automation.id).toBeTruthy()

      await expectVirtualDeviceState(virtual, targetSourceId, { on: true }, 130_000)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
