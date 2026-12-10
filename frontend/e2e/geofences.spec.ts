import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createAutomation, createWorkflow, json, newApiContext, portList, waitFor } from './support/api'
import { loginThroughUi, switchToAdvancedView } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Geofences', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run geofence E2E tests.')

  test('Create geofence on map page', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-geo-create`

    try {
      await resetDatabase(api)
      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Geofences' }).click()
      await expect(page.getByText(/Zoom \d+/)).toBeVisible()

      await page.getByRole('button', { name: 'New geofence' }).click()
      await page.getByLabel('Name').fill(`Test Geofence ${suffix}`)
      await page.getByLabel('Latitude').fill('52.229676')
      await page.getByLabel('Longitude').fill('21.012229')
      await page.getByLabel('Radius (meters)').fill('150')
      await page.getByRole('button', { name: 'Create geofence' }).click()

      await expect(page.getByText(`Test Geofence ${suffix}`).first()).toBeVisible()
      await expect(page.getByText('Radius: 150 m').first()).toBeVisible()

      const geofences = await json<Array<{ name: string; latitude: number; longitude: number; radiusMeters: number }>>(
        await api.get('/api/geofences'),
        'list geofences after create',
      )
      expect(geofences).toContainEqual(expect.objectContaining({
        name: `Test Geofence ${suffix}`,
        latitude: 52.229676,
        longitude: 21.012229,
        radiusMeters: 150,
      }))
    } finally {
      await api.dispose()
    }
  })

  test('Geofence enter trigger in automation executes workflow', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-geo-enter`

    try {
      await resetDatabase(api)
      const geofence = await createGeofence(api, `Enter Zone ${suffix}`, 52.229676, 21.012229, 120)
      const automation = await createGeofenceAutomation(api, `Enter Automation ${suffix}`, 'GeofenceEnter', geofence.id)

      await moveUntilExecution(api, automation.id, [
        { latitude: 52.2325, longitude: 21.012229 },
        { latitude: 52.229676, longitude: 21.012229 },
      ])
    } finally {
      await api.dispose()
    }
  })

  test('Geofence exit trigger in automation executes workflow', async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-geo-exit`

    try {
      await resetDatabase(api)
      const geofence = await createGeofence(api, `Exit Zone ${suffix}`, 52.229676, 21.012229, 120)
      const automation = await createGeofenceAutomation(api, `Exit Automation ${suffix}`, 'GeofenceLeave', geofence.id)

      await moveUntilExecution(api, automation.id, [
        { latitude: 52.229676, longitude: 21.012229 },
        { latitude: 52.2325, longitude: 21.012229 },
      ])
    } finally {
      await api.dispose()
    }
  })

  test('Delete geofence', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-geo-delete`

    try {
      await resetDatabase(api)
      await createGeofence(api, `Delete Geofence ${suffix}`, 52.229676, 21.012229, 90)

      await loginThroughUi(page)
      await switchToAdvancedView(page)
      await page.getByRole('link', { name: 'Geofences' }).click()
      await expect(page.getByRole('heading', { name: `Delete Geofence ${suffix}` })).toBeVisible()
      await page.getByRole('button', { name: `Delete Delete Geofence ${suffix}` }).click()

      const confirmDialog = page.getByRole('dialog', { name: 'Delete geofence' })
      await confirmDialog.getByRole('button', { name: 'Delete' }).click()
      await expect(page.getByText(`Delete Geofence ${suffix}`)).toHaveCount(0)

      const geofences = await json<Array<{ name: string }>>(await api.get('/api/geofences'), 'list geofences after delete')
      expect(geofences.some((geofence) => geofence.name === `Delete Geofence ${suffix}`)).toBe(false)
    } finally {
      await api.dispose()
    }
  })
})

async function createGeofence(api: APIRequestContext, name: string, latitude: number, longitude: number, radiusMeters: number) {
  return json<{ id: string; name: string }>(
    await api.post('/api/geofences', {
      data: { name, latitude, longitude, radiusMeters },
    }),
    `create geofence ${name}`,
  )
}

async function createGeofenceAutomation(
  api: APIRequestContext,
  name: string,
  triggerTypeId: 'GeofenceEnter' | 'GeofenceLeave',
  geofenceId: string,
) {
  const workflow = await createWorkflow(api, `${name} Workflow`, 'E2E geofence trigger workflow', {
    nodes: [
      {
        id: 'mark-triggered',
        blockTypeId: 'CSharpScript',
        position: { x: 100, y: 100 },
        configuration: {
          Code: 'Output["Triggered"] = true;',
          OutputPorts: portList({ Triggered: 'Boolean' }),
        },
      },
    ],
    edges: [],
  })

  return createAutomation(api, name, 'E2E geofence automation', workflow.id, [
    { triggerTypeId, configurationJson: JSON.stringify({ geofenceId }) },
  ])
}

async function moveUntilExecution(
  api: APIRequestContext,
  automationId: string,
  positions: Array<{ latitude: number; longitude: number }>,
) {
  await waitFor(`automation ${automationId} execution`, async () => {
    for (const position of positions) {
      await expect(
        await api.post('/api/locations/me', {
          data: {
            ...position,
            altitude: null,
            accuracy: 5,
            speed: null,
            heading: null,
            recordedAtUtc: new Date().toISOString(),
            deviceKind: 0,
            reporterLabel: 'e2e-phone',
          },
        }),
        `post location ${JSON.stringify(position)}`,
      ).toBeOK()
    }

    const executions = await api.get(`/api/automations/${automationId}/executions`)
    if (!executions.ok()) return null
    const body = await executions.json() as { items?: unknown[] } | unknown[]
    const items = Array.isArray(body) ? body : (body.items ?? [])
    return items.length > 0 ? items : null
  }, 90_000, 2_000)
}
