import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Locator, type Page } from '@playwright/test'
import { json, newApiContext, waitFor } from '../support/api'
import { loginAsAdmin, resetDatabase } from '../support/functional-fixtures'

test.describe('Dashboard Map Widget (UI-driven geofence edit)', () => {
  test('UI edit of the geofence updates the widget circle path after dashboard reload', async ({ page, request }) => {
    test.setTimeout(90_000)
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)

      const suffix = randomUUID().slice(0, 8)
      const dashboardName = `Map Dashboard ${suffix}`
      const geofenceName = `Home Zone ${suffix}`

      const geofence = await json<{ id: string }>(
        await api.post('/api/geofences', {
          data: {
            name: geofenceName,
            latitude: 52.2297,
            longitude: 21.0122,
            radiusMeters: 350,
          },
        }),
        'create geofence',
      )

      const nowMs = Date.now()
      await postLocation(api, 52.2080, 20.9880, new Date(nowMs - 3 * 3600 * 1000).toISOString())
      await postLocation(api, 52.2200, 21.0060, new Date(nowMs - 2 * 3600 * 1000).toISOString())
      await postLocation(api, 52.2297, 21.0122, new Date(nowMs - 30 * 1000).toISOString())

      const dashboard = await json<{ id: string }>(
        await api.post('/api/dashboards/personal', {
          data: {
            name: dashboardName,
            definitionJson: JSON.stringify({
              version: 1,
              rootContainer: {
                id: randomUUID(),
                layout: 'leaf',
                sizes: [],
                children: [],
                widgets: [
                  {
                    id: 'map-w1',
                    type: 'map',
                    label: 'Integrated Map',
                    centerLat: 52.2297,
                    centerLng: 21.0122,
                    zoom: 12,
                    showLocations: true,
                    showGeofences: true,
                    historyHours: 24,
                  },
                ],
              },
            }),
          },
        }),
        'create dashboard',
      )
      await expect(
        await api.put('/api/dashboards/tabs', {
          data: { tabs: [{ dashboardId: dashboard.id, dashboardType: 'personal', sortOrder: 0 }] },
        }),
        'pin dashboard tab',
      ).toBeOK()

      await loginAsAdmin(page)
      await openDashboard(page, dashboardName)

      await expect(
        page.getByTestId('widget-header-title').filter({ hasText: 'Integrated Map' }),
      ).toBeVisible()
      const mapRoot = page.getByTestId('map-widget-root')
      await expect(mapRoot).toBeVisible()
      const initialGeofencePath = mapRoot.locator('path.map-widget-geofence').first()
      await expect(initialGeofencePath).toBeVisible()
      const initialPathD = await getRequiredAttribute(initialGeofencePath, 'd')

      await page.goto('/app/geofences')
      await expect(
        page.getByRole('heading', { name: /Geofences/i }).first(),
      ).toBeVisible({ timeout: 10_000 })

      const row = page.locator('div').filter({ hasText: geofenceName }).first()
      await expect(row).toBeVisible()
      await row.getByRole('button', { name: 'Edit' }).first().click()

      const radiusField = page.getByRole('textbox', { name: /Radius/i })
      await expect(radiusField).toBeVisible({ timeout: 10_000 })
      await radiusField.fill('1500')
      await page.getByRole('button', { name: /Save changes/i }).click()

      await waitFor(
        'the geofence radius to be saved',
        async () => {
          const fresh = await json<{ radiusMeters: number }>(
            await api.get(`/api/geofences/${geofence.id}`),
            'verify radius',
          )
          return fresh.radiusMeters === 1500
        },
        10_000,
        250,
      )

      await openDashboard(page, dashboardName)
      const updatedMapRoot = page.getByTestId('map-widget-root')
      await expect(updatedMapRoot).toBeVisible()
      const updatedGeofencePath = updatedMapRoot.locator('path.map-widget-geofence').first()
      await expect(updatedGeofencePath).toBeVisible()
      const updatedPathD = await getRequiredAttribute(updatedGeofencePath, 'd')
      expect(updatedPathD, 'geofence circle path must change after UI radius edit').not.toBe(initialPathD)
    } finally {
      await api.dispose()
    }
  })
})

async function postLocation(
  api: APIRequestContext,
  latitude: number,
  longitude: number,
  recordedAtUtc: string,
) {
  await expect(
    await api.post('/api/locations/me', {
      data: {
        latitude,
        longitude,
        altitude: null,
        accuracy: 5,
        speed: null,
        heading: null,
        recordedAtUtc,
        deviceKind: 0,
        reporterLabel: 'e2e-phone',
      },
    }),
    `post location ${latitude},${longitude}`,
  ).toBeOK()
}

async function openDashboard(page: Page, dashboardName: string) {
  await page.goto('/app/dashboard')
  await page.getByRole('tab', { name: dashboardName }).click()
  await page.addStyleTag({ content: '.leaflet-container { min-height: 320px !important; height: 320px !important; }' })
  await page.evaluate(() => window.dispatchEvent(new Event('resize')))
  await expect(page.locator('.leaflet-container')).toBeVisible()
}

async function getRequiredAttribute(locator: Locator, attribute: string) {
  const value = await locator.getAttribute(attribute)
  expect(value, `expected "${attribute}" attribute`).toBeTruthy()
  return value ?? ''
}
