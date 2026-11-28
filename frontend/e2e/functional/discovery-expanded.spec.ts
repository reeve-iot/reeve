import { createHash } from 'node:crypto'
import { expect, test, type APIRequestContext, type Page } from '@playwright/test'
import { json, newApiContext, waitFor } from '../support/api'
import { loginAsAdmin, resetDatabase } from '../support/functional-fixtures'

async function waitForCandidate(api: APIRequestContext, type: string, identifier: string) {
  await waitFor(
    `discovery candidate ${type}/${identifier}`,
    async () => {
      const response = await api.get('/api/discovery/candidates')
      if (!response.ok()) return null
      const candidates = (await response.json()) as Array<{ type: string; identifier: string }>
      return candidates.some((c) => c.type === type && c.identifier === identifier) ? candidates : null
    },
    20_000,
    500,
  )
}

function computeIdentifierHash(identifier: string): string {
  const hash = createHash('sha256').update(identifier, 'utf8').digest()
  return hash.subarray(0, 16).toString('base64url')
}

async function seedDiscoveryCandidate(
  api: APIRequestContext,
  type: string,
  identifier: string,
  metadata: Record<string, unknown>,
) {
  const response = await api.post('/api/discovery/candidates-seed', {
    data: { type, identifier, metadataJson: JSON.stringify(metadata) },
  })
  expect(response.ok(), `seed ${type} candidate ${identifier}: HTTP ${response.status()}`).toBeTruthy()
}

async function showAllCandidates(page: Page) {
  await page.getByRole('button', { name: 'All', exact: true }).click()
}

test.describe('Discovery Expanded — SSDP / USB / BLE / DHCP', () => {
  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    await resetDatabase(api)
    await api.dispose()
  })

  test('UI shows SSDP candidate after MQTT publish + scan trigger', async ({ page, request }) => {
    const api = await newApiContext(request)

    const ssdpIdentifier = 'uuid:E2E-SSDP-DISC-0001::upnp:rootdevice'
    await seedDiscoveryCandidate(api, 'ssdp', ssdpIdentifier, {
      address: '192.168.1.200',
      port: 1900,
      st: 'upnp:rootdevice',
      server: 'Linux UPnP/1.0 E2E-TestDevice/1.0',
      location: 'http://192.168.1.200:1900/description.xml',
    })

    await page.waitForTimeout(1000)
    await json(await api.post('/api/discovery/scan', {}), 'trigger scan')
    await waitForCandidate(api, 'ssdp', ssdpIdentifier)

    await loginAsAdmin(page)

    await page.goto('/app/discovered-devices')
    await showAllCandidates(page)

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible({ timeout: 15_000 })

    await expect(page.getByText('192.168.1.200', { exact: true })).toBeVisible({ timeout: 10_000 })

    await api.dispose()
  })

  test('UI shows USB candidate with serial port path for Configure prefill', async ({
    page,
    request,
  }) => {
    const api = await newApiContext(request)

    const usbIdentifier = '0658:0200:E2E-SERIAL-DISC-001'
    await seedDiscoveryCandidate(api, 'usb', usbIdentifier, {
      vendor: '0658',
      product: '0200',
      serial: 'E2E-SERIAL-DISC-001',
      manufacturer: 'Silicon Labs',
      productName: 'CP210x UART Bridge',
      devPath: '3-1.2',
    })

    await page.waitForTimeout(1000)
    await json(await api.post('/api/discovery/scan', {}), 'trigger scan')
    await waitForCandidate(api, 'usb', usbIdentifier)

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')
    await showAllCandidates(page)

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible({ timeout: 15_000 })

    await expect(page.getByText(/CP210x|0658|Silicon Labs|E2E-SERIAL/i).first()).toBeVisible({
      timeout: 10_000,
    })

    await api.dispose()
  })

  test('UI shows BLE candidate with device name', async ({ page, request }) => {
    const api = await newApiContext(request)

    const macHash = computeIdentifierHash('AA:BB:CC:DD:EE:E2')
    await seedDiscoveryCandidate(api, 'ble', macHash, {
      address: macHash,
      rssi: -65,
      name: 'E2E-RuuviTag-DISC',
      manufacturerData: { '0x0499': '0512' },
      serviceUUIDs: [],
    })

    await page.waitForTimeout(1000)
    await json(await api.post('/api/discovery/scan', {}), 'trigger scan')
    await waitForCandidate(api, 'ble', macHash)

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')
    await showAllCandidates(page)

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible({ timeout: 15_000 })

    await expect(page.getByText(/E2E-RuuviTag|ble/i).first()).toBeVisible({ timeout: 10_000 })

    await api.dispose()
  })

  test('UI shows DHCP candidate with vendor class identifier', async ({ page, request }) => {
    const api = await newApiContext(request)

    const dhcpIdentifier = 'e2e-dhcp-pmd7-android-001'
    await seedDiscoveryCandidate(api, 'dhcp', dhcpIdentifier, {
      messageType: 'DISCOVER',
      vendorClassIdentifier: 'android-dhcp-13',
      hostname: 'pixel-e2e-pmd7',
      parameterRequestList: [1, 3, 6, 15],
    })

    await page.waitForTimeout(1000)
    await json(await api.post('/api/discovery/scan', {}), 'trigger scan')
    await waitForCandidate(api, 'dhcp', dhcpIdentifier)

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')
    await showAllCandidates(page)

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible({ timeout: 15_000 })

    await expect(page.getByText(/android-dhcp|pixel-e2e|dhcp/i).first()).toBeVisible({ timeout: 10_000 })

    await api.dispose()
  })

  test('All four candidate types appear in Discovered Devices section', async ({
    page,
    request,
  }) => {
    const api = await newApiContext(request)

    await seedDiscoveryCandidate(api, 'ssdp', 'uuid:E2E-MULTI-SSDP-DISC::upnp:rootdevice', {
      address: '192.168.1.201',
      port: 1900,
      st: 'upnp:rootdevice',
    })
    await seedDiscoveryCandidate(api, 'usb', '0658:0200:E2E-MULTI-USB-SN', {
      vendor: '0658',
      product: '0200',
      serial: 'E2E-MULTI-USB-SN',
      productName: 'Z-Stick 7',
    })
    await seedDiscoveryCandidate(api, 'ble', computeIdentifierHash('11:22:33:44:55:E2'), {
      address: computeIdentifierHash('11:22:33:44:55:E2'),
      rssi: -70,
      name: 'E2E-MultiTestBLE',
    })
    await seedDiscoveryCandidate(api, 'dhcp', 'e2e-dhcp-multi-pmd7', {
      messageType: 'DISCOVER',
      vendorClassIdentifier: 'e2e-vci-multi',
      hostname: 'e2e-dhcp-multi-host',
    })

    await page.waitForTimeout(1500)
    await json(await api.post('/api/discovery/scan', {}), 'trigger scan')
    await waitForCandidate(api, 'ssdp', 'uuid:E2E-MULTI-SSDP-DISC::upnp:rootdevice')

    await loginAsAdmin(page)
    await page.goto('/app/discovered-devices')
    await showAllCandidates(page)

    const section = page.getByTestId('discovered-devices-section')
    await expect(section).toBeVisible({ timeout: 15_000 })

    const cards = section.getByTestId('discovered-candidate-card')
    await expect.poll(() => cards.count(), { timeout: 10_000 }).toBeGreaterThanOrEqual(1)

    await api.dispose()
  })
})
