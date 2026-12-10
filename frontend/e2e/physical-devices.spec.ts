import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { RUN_ID } from './support/env'
import { json, newApiContext, newVirtualDevicesContext, waitFor } from './support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { gotoPhysicalDeviceInventory, loginThroughUi, switchToAdvancedView } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

interface PhysicalDeviceSummary {
  deviceSourceId: string
  logicalDeviceId: string
  logicalDeviceDisplayName: string
  displayName: string
  externalId: string
  health: string
  isActiveSource: boolean
}

interface SimulatorDevice {
  sourceId: string
  state: { on?: boolean }
}

async function physicalDevices(api: APIRequestContext): Promise<PhysicalDeviceSummary[]> {
  return json<PhysicalDeviceSummary[]>(await api.get('/api/devices/sources'), 'list physical devices')
}

async function bothSourcesOf(api: APIRequestContext, logicalDeviceId: string) {
  return waitFor('both sources of the merged device', async () => {
    const sources = (await physicalDevices(api)).filter((source) => source.logicalDeviceId === logicalDeviceId)
    if (sources.length !== 2) return null
    const active = sources.find((source) => source.isActiveSource)
    const inactive = sources.find((source) => !source.isActiveSource)
    return active && inactive ? { active, inactive } : null
  })
}

async function simulatorState(virtual: APIRequestContext, externalId: string): Promise<boolean | undefined> {
  const devices = await json<SimulatorDevice[]>(await virtual.get('/api/devices'), 'read simulator devices')
  return devices.find((device) => device.sourceId === externalId)?.state.on
}

function cardFor(page: Page, text: string) {
  return page.getByTestId('physical-device-card').filter({ hasText: text })
}

test.describe('Physical devices — the per-source surface', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the physical devices e2e walk.')

  test('a merged device is two cards, and each one is only itself', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(300_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-phys`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)

      const alphaExternalId = `e2e-phys-alpha-${suffix}`
      const bravoExternalId = `e2e-phys-bravo-${suffix}`
      const alphaName = `Phys Alpha ${suffix}`
      const bravoName = `Phys Bravo ${suffix}`

      await createVirtualLight(virtual, alphaExternalId, alphaName)
      await createVirtualLight(virtual, bravoExternalId, bravoName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      const alphaDevice = await waitForDeviceBySourceId(api, alphaExternalId)
      const bravoDevice = await waitForDeviceBySourceId(api, bravoExternalId)

      await expect(
        await api.post(`/api/logical-devices/${alphaDevice.id}/merge/${bravoDevice.id}`),
        'merge bravo into alpha',
      ).toBeOK()

      const logicalDeviceId = alphaDevice.id
      const { active, inactive } = await bothSourcesOf(api, logicalDeviceId)
      expect(active.externalId, 'the two feeds must be distinguishable by external id').not.toBe(inactive.externalId)

      await loginThroughUi(page)
      await switchToAdvancedView(page)

      await expect(page.getByRole('link', { name: 'Physical devices', exact: true })).toBeVisible()

      await gotoPhysicalDeviceInventory(page)

      const activeCard = cardFor(page, active.externalId)
      const inactiveCard = cardFor(page, inactive.externalId)
      await expect(activeCard, 'exactly one card for the active feed').toHaveCount(1)
      await expect(inactiveCard, 'exactly one card for the non-active feed').toHaveCount(1)
      await expect(activeCard).not.toContainText(inactive.externalId)
      await expect(inactiveCard).not.toContainText(active.externalId)
      await expect(activeCard.getByTestId('device-status')).toContainText(/^(Online|Degraded|Offline|Not reporting)/)
      await expect(inactiveCard.getByTestId('device-status')).toContainText(/^(Online|Degraded|Offline|Not reporting)/)
      await expect(activeCard).not.toContainText(/Primary|Secondary/)
      await expect(inactiveCard).not.toContainText(/Primary|Secondary/)

      await page.goto('/app/logical-devices', { waitUntil: 'domcontentloaded' })
      const logicalCard = page
        .locator('[data-testid="logical-device-card"]')
        .filter({ hasText: active.logicalDeviceDisplayName })
      await expect(logicalCard, 'the merged device appears once on the logical page').toHaveCount(1)
      await expect(logicalCard).not.toContainText(active.externalId)
      await expect(logicalCard).not.toContainText(inactive.externalId)

      await gotoPhysicalDeviceInventory(page)
      await inactiveCard.getByRole('link', { name: `Open ${inactive.displayName} detail` }).click()
      await expect(page).toHaveURL(new RegExp(`/app/devices/sources/${inactive.deviceSourceId}$`))

      await expect(page.getByRole('heading', { name: inactive.displayName })).toBeVisible()
      await page.getByRole('tab', { name: 'Diagnostics' }).click()
      await page.getByRole('button', { name: 'Source identifiers' }).click()
      await expect(page.getByText(inactive.deviceSourceId, { exact: true })).toBeVisible()
      await expect(page.getByText(active.deviceSourceId, { exact: true })).toHaveCount(0)
      await expect(page.getByText(inactive.externalId, { exact: true }).first()).toBeVisible()
      await expect(page.getByText(active.externalId, { exact: true })).toHaveCount(0)
      await page.getByRole('tab', { name: 'Overview' }).click()
      await expect(page.getByText(new RegExp(`^${inactive.health}( · |$)`)).first()).toBeVisible()
      await expect(page.getByText(/ · Secondary source · /).first()).toBeVisible()
      await expect(page.getByText(/ · Primary source · /)).toHaveCount(0)

      const sourceDetail = async (sourceId: string) =>
        json<{ recentCommands: Array<{ commandName: string }> }>(
          await api.get(`/api/devices/sources/${sourceId}`),
          `read source ${sourceId}`,
        )

      expect((await sourceDetail(inactive.deviceSourceId)).recentCommands, 'no command logged yet').toHaveLength(0)
      expect((await sourceDetail(active.deviceSourceId)).recentCommands, 'no command logged yet').toHaveLength(0)
      expect(await simulatorState(virtual, active.externalId), 'the sibling feed starts off').toBe(false)

      await page.getByTestId(`device-control-${inactive.deviceSourceId}`).getByTestId('device-toggle-switch').click()

      const commanded = await waitFor(
        'the toggle dispatches to this source',
        async () => {
          const detail = await sourceDetail(inactive.deviceSourceId)
          return detail.recentCommands.length > 0 ? detail : null
        },
        30_000,
      )
      expect(commanded.recentCommands[0].commandName, 'the capability the toggle sent').toBe('light.isOn')

      expect((await sourceDetail(active.deviceSourceId)).recentCommands, 'the sibling was not commanded').toHaveLength(0)
      expect(await simulatorState(virtual, active.externalId), 'the sibling feed did not turn on').toBe(false)

      const renamedName = `Renamed Bravo ${suffix}`
      await page.getByTestId('device-rename-button').click()
      const renameDialog = page.getByRole('dialog').filter({ hasText: 'Rename' })
      await renameDialog.getByRole('textbox', { name: 'Name', exact: true }).fill(renamedName)
      await renameDialog.getByRole('button', { name: 'Save' }).click()
      await expect(page.getByRole('heading', { name: renamedName })).toBeVisible()

      const afterRename = await bothSourcesOf(api, logicalDeviceId)
      expect(afterRename.inactive.displayName, 'the renamed feed took the new name').toBe(renamedName)
      expect(afterRename.active.displayName, 'the sibling feed kept its own name').toBe(active.displayName)
      const logicalAfterRename = await json<{ friendlyName: string }>(
        await api.get(`/api/logical-devices/${logicalDeviceId}`),
        'read the logical device after the source rename',
      )
      expect(logicalAfterRename.friendlyName, 'the merged device kept its own name').toBe(active.logicalDeviceDisplayName)

      await gotoPhysicalDeviceInventory(page)
      await expect(cardFor(page, renamedName), 'the renamed card').toHaveCount(1)
      await expect(cardFor(page, inactive.displayName), 'the old name is gone').toHaveCount(0)
      await expect(cardFor(page, active.displayName), 'the sibling card is untouched').toHaveCount(1)

      await expect(
        await virtual.delete(`/api/devices/${inactive.externalId}`),
        'drop the non-active feed from the simulator so discovery cannot re-create it',
      ).toBeOK()

      await page.goto(`/app/devices/sources/${inactive.deviceSourceId}`, { waitUntil: 'domcontentloaded' })
      await page.getByRole('button', { name: 'More actions' }).click()
      await page.getByRole('menuitem', { name: 'Remove source' }).click()
      await page.getByRole('button', { name: 'Remove source permanently' }).click()
      await expect(page).toHaveURL(new RegExp(`/app/logical-devices/${logicalDeviceId}$`))

      await expect(
        await api.get(`/api/devices/sources/${inactive.deviceSourceId}`),
        'the removed source is gone',
      ).not.toBeOK()
      await expect(
        await api.get(`/api/devices/sources/${active.deviceSourceId}`),
        'the sibling source survives',
      ).toBeOK()
      await expect(
        await api.get(`/api/logical-devices/${logicalDeviceId}`),
        'the merged device survives its first feed being removed',
      ).toBeOK()

      await gotoPhysicalDeviceInventory(page)
      await expect(cardFor(page, renamedName), 'the removed feed left the inventory').toHaveCount(0)
      await expect(cardFor(page, active.externalId), 'the sibling card is still listed').toHaveCount(1)

      await expect(
        await virtual.delete(`/api/devices/${active.externalId}`),
        'drop the last feed from the simulator too',
      ).toBeOK()

      await page.goto(`/app/devices/sources/${active.deviceSourceId}`, { waitUntil: 'domcontentloaded' })
      await page.getByRole('button', { name: 'More actions' }).click()
      await page.getByRole('menuitem', { name: 'Remove source' }).click()
      await page.getByRole('button', { name: 'Remove source permanently' }).click()
      await expect(page).toHaveURL(/\/app\/devices(?:[?#]|$)/)

      await expect(
        await api.get(`/api/devices/sources/${active.deviceSourceId}`),
        'the last source is gone',
      ).not.toBeOK()
      await expect(
        await api.get(`/api/logical-devices/${logicalDeviceId}`),
        'a logical device with zero sources is not representable, so it went too',
      ).not.toBeOK()

      await gotoPhysicalDeviceInventory(page)
      await expect(cardFor(page, active.externalId), 'neither feed is listed any more').toHaveCount(0)
      await expect(cardFor(page, renamedName)).toHaveCount(0)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
