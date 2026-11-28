import { expect, test } from '@playwright/test'
import { json, newApiContext } from '../support/api'
import { loginAsAdmin, resetDatabase } from '../support/functional-fixtures'

test.describe('Discovery Candidates UI', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('renders candidate card with metadata, suggested plugin chip and action buttons', async ({ page, request }) => {
    const api = await newApiContext(request)

    await json(
      await api.post('/api/discovery/candidates-seed', {
        data: {
          type: 'mdns',
          identifier: 'test-device._esphomelib._tcp.local',
          suggestedPluginTypeId: 'virtual-devices',
          metadataJson: JSON.stringify({
            host: 'test-device.local',
            port: 6053,
            instanceName: 'test-device',
            serviceType: '_esphomelib._tcp.local',
          }),
        },
      }),
      'seed candidate',
    )

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')

    await expect(page.getByTestId('discovered-devices-section')).toBeVisible()
    const card = page.getByTestId('discovered-candidate-card').filter({ hasText: 'test-device' })
    await expect(card).toBeVisible()
    await expect(card.getByText('test-device.local', { exact: true })).toBeVisible()
    await expect(card.getByText('6053', { exact: true })).toBeVisible()

    await expect(card.getByText('virtual-devices').first()).toBeVisible()
    await expect(card.getByRole('button', { name: /configure with/i })).toBeVisible()
    await expect(card.getByRole('button', { name: /dismiss/i })).toBeVisible()

    await api.dispose()
  })

  test('dismiss button removes the candidate from the list and persists via API', async ({ page, request }) => {
    const api = await newApiContext(request)

    const candidateResponse = await json(
      await api.post('/api/discovery/candidates-seed', {
        data: {
          type: 'mdns',
          identifier: 'device-to-dismiss._esphomelib._tcp.local',
          suggestedPluginTypeId: null,
          metadataJson: JSON.stringify({
            host: 'device-to-dismiss.local',
            port: 6053,
            instanceName: 'device-to-dismiss',
            serviceType: '_esphomelib._tcp.local',
          }),
        },
      }),
      'seed candidate',
    )
    const candidateId = candidateResponse.id

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')

    await page.getByRole('button', { name: 'All', exact: true }).click()

    const card = page.getByTestId('discovered-candidate-card').filter({ hasText: 'device-to-dismiss' })
    const dismissButton = card.getByRole('button', { name: /dismiss/i })
    await dismissButton.click()

    const confirmDialog = page.getByRole('dialog')
    if (await confirmDialog.isVisible().catch(() => false)) {
      await confirmDialog.getByRole('button', { name: /confirm|yes|dismiss/i }).last().click()
    }

    await expect(card).not.toBeVisible()

    const candidatesResponse = await json(
      await api.get('/api/discovery/candidates?dismissed=false'),
      'list active candidates',
    )
    const stillVisible = (candidatesResponse as Array<{ id: string }>).some((c) => c.id === candidateId)
    expect(stillVisible).toBe(false)

    await api.dispose()
  })

  test('Configure button opens the new-instance form on the Instances tab', async ({ page, request }) => {
    const api = await newApiContext(request)

    await json(
      await api.post('/api/discovery/candidates-seed', {
        data: {
          type: 'mdns',
          identifier: 'espdev._esphomelib._tcp.local',
          suggestedPluginTypeId: 'virtual-devices',
          metadataJson: JSON.stringify({
            host: 'espdev.local',
            port: 6053,
            instanceName: 'espdev',
            serviceType: '_esphomelib._tcp.local',
          }),
        },
      }),
      'seed candidate',
    )

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')

    const card = page.getByTestId('discovered-candidate-card').filter({ hasText: 'espdev' })
    const configureButton = card.getByRole('button', { name: /configure with/i })
    await configureButton.click()

    await expect(page.getByText('New instance')).toBeVisible()
    await expect(page.getByText(/Configure a new .* instance\./)).toBeVisible()
    await expect(page.getByLabel(/display name/i)).toBeVisible()

    await api.dispose()
  })

  test('empty state surfaces explicit "no devices" copy when no candidates exist', async ({ page, request }) => {
    const api = await newApiContext(request)

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible()
    await expect(section.getByText(/no discovered devices/i)).toBeVisible()
    await expect(section.getByText(/trigger a scan/i)).toBeVisible()
    await expect(page.getByTestId('discovered-candidate-card')).toHaveCount(0)

    await api.dispose()
  })
})
