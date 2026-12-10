import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext, waitFor } from '../support/api'
import {
  createVirtualDevice,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface MergeSuggestionDto {
  id: string
  leftLogicalDeviceId: string
  rightLogicalDeviceId: string
  matchKind: 'Ieee' | 'Mac' | 'Ip'
  matchValue: string
  dismissed: boolean
}

test.describe('Logical devices · Merge Suggestions', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run merge suggestions e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('empty state renders "No pending merge suggestions" copy when no duplicates detected', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ms-empty`

    try {
      const initial = await json<MergeSuggestionDto[]>(
        await api.get('/api/merge-suggestions'),
        'list merge suggestions',
      )
      expect(initial).toHaveLength(0)

      await loginThroughUi(page)
      await page.goto('/app/merge-suggestions')

      await expect(page.getByRole('heading', { name: 'Merge Suggestions' })).toBeVisible()
      await expect(page.getByText('No pending merge suggestions.')).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test.fixme(
    'two virtual devices with the same IEEE produce a merge suggestion in the UI',
    async ({ page, request: baseRequest }, testInfo) => {
      const api = await newApiContext(baseRequest)
      const virtual = await newVirtualDevicesContext(baseRequest)
      const suffix = `${RUN_ID}-r${testInfo.retry}-ms-detect`
      const sharedIeee = `00:11:22:33:44:55:66:${(testInfo.workerIndex + 10).toString(16)}`

      try {
        await resetVirtualDevices(virtual)
        await createVirtualDevice(virtual, `e2e-dup-zigbee-${suffix}`, `Zigbee Bulb ${suffix}`, 'Light', {
          on: false, brightness: 50,
        })
        await createVirtualDevice(virtual, `e2e-dup-cloud-${suffix}`, `Cloud Bulb ${suffix}`, 'Light', {
          on: false, brightness: 50,
        })
        void sharedIeee

        const pluginId = await ensureVirtualDevicesPlugin(api)
        await resyncVirtualDevices(api, pluginId)
        await waitForDeviceBySourceId(api, `e2e-dup-zigbee-${suffix}`)
        await waitForDeviceBySourceId(api, `e2e-dup-cloud-${suffix}`)

        const suggestion = await waitFor<MergeSuggestionDto>(
          'merge suggestion for shared IEEE',
          async () => {
            const list = await json<MergeSuggestionDto[]>(
              await api.get('/api/merge-suggestions'),
              'poll merge suggestions',
            )
            return list.find((s) => s.matchKind === 'Ieee' && s.matchValue.includes(sharedIeee)) ?? null
          },
          15_000,
        )

        await loginThroughUi(page)
        await page.goto('/app/merge-suggestions')

        const card = page.locator('.MuiCard-root').filter({ hasText: `Zigbee Bulb ${suffix}` })
        await expect(card).toContainText(`Cloud Bulb ${suffix}`)
        await expect(card).toContainText('IEEE Address')

        void suggestion
      } finally {
        await virtual.dispose()
        await api.dispose()
      }
    },
  )

  test.fixme(
    'accepting a merge suggestion collapses both LogicalDevices into one',
    async () => {
    },
  )

  test.fixme(
    'dismissing a merge suggestion removes it from the list and marks dismissed in API',
    async () => {
    },
  )
})
