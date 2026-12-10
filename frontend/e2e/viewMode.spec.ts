import { expect, test, type Page, type Route } from '@playwright/test'
import { RUN_ID } from './support/env'
import { loginThroughUi } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

const PREFERENCES_ENDPOINT = '/api/users/me/preferences'
const VIEW_MODE_STORAGE_KEY = 'reeve.viewMode'
const SIBLING_PROPERTY_KEY = 'e2e.viewModeSiblingProbe'
const SIBLING_PROPERTY_VALUE = `keep-me-${RUN_ID}`

interface UserPreferencesBody {
  favoriteDeviceIds?: string[]
  customProperties?: Record<string, unknown>
}

interface FirstPaintRecord {
  seededCache: string | null
  navSeen: boolean
  navHadAdvancedItem: boolean | null
}

declare global {
  interface Window {
    __viewModeFirstPaint?: FirstPaintRecord
  }
}

async function readPreferences(page: Page): Promise<UserPreferencesBody> {
  const response = await page.request.get(PREFERENCES_ENDPOINT)
  expect(response.ok(), `GET ${PREFERENCES_ENDPOINT} -> ${response.status()}`).toBeTruthy()
  return (await response.json()) as UserPreferencesBody
}

async function writePreferences(page: Page, body: UserPreferencesBody): Promise<void> {
  const response = await page.request.put(PREFERENCES_ENDPOINT, { data: body })
  expect(response.ok(), `PUT ${PREFERENCES_ENDPOINT} -> ${response.status()}`).toBeTruthy()
}

async function installFirstPaintRecorder(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const readSeed = (): string | null => {
      try {
        return window.localStorage.getItem('reeve.viewMode')
      } catch {
        return null
      }
    }
    const record: FirstPaintRecord = {
      seededCache: readSeed(),
      navSeen: false,
      navHadAdvancedItem: null,
    }
    window.__viewModeFirstPaint = record

    const capture = () => {
      if (record.navSeen) return
      if (!document.querySelector('a[href="/app/devices"]')) return
      record.navSeen = true
      record.navHadAdvancedItem = document.querySelector('a[href="/app/logical-devices"]') !== null
    }

    new MutationObserver(capture).observe(document, { childList: true, subtree: true })
    capture()
  })
}

const navLink = (page: Page, name: string) => page.getByRole('link', { name, exact: true })

const viewModeSegment = (page: Page, name: 'Basic view' | 'Advanced view') =>
  page.getByRole('button', { name, exact: true }).filter({ visible: true })

test.describe('View mode (Basic/Advanced)', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run view-mode E2E tests.')

  test('view-mode toggle persists across a real reload', async ({ page }) => {
    await loginThroughUi(page, undefined, undefined, { view: 'basic' })

    const before = await readPreferences(page)
    await writePreferences(page, {
      favoriteDeviceIds: before.favoriteDeviceIds ?? [],
      customProperties: {
        ...(before.customProperties ?? {}),
        [SIBLING_PROPERTY_KEY]: SIBLING_PROPERTY_VALUE,
        viewMode: 'basic',
      },
    })
    await page.evaluate((key) => window.localStorage.removeItem(key), VIEW_MODE_STORAGE_KEY)
    await page.reload({ waitUntil: 'domcontentloaded' })

    const devices = navLink(page, 'Physical devices')
    const logicalDevices = navLink(page, 'Logical devices')
    const logicalDevicesByHref = page.locator('nav a[href="/app/logical-devices"]')

    await expect(viewModeSegment(page, 'Advanced view')).toBeVisible()
    await expect(navLink(page, 'Scenes')).toBeVisible()
    await expect(devices).toHaveCount(0)
    await expect(logicalDevices).toHaveCount(0)
    await expect(logicalDevicesByHref).toHaveCount(0)

    await viewModeSegment(page, 'Advanced view').click()
    await expect(logicalDevices).toBeVisible()
    await expect(logicalDevicesByHref).toHaveCount(1)
    await expect(devices).toBeVisible()

    await expect
      .poll(
        async () => (await readPreferences(page)).customProperties?.viewMode,
        { message: `${PREFERENCES_ENDPOINT} never recorded viewMode=advanced` },
      )
      .toBe('advanced')

    const persisted = await readPreferences(page)
    expect(persisted.customProperties?.[SIBLING_PROPERTY_KEY]).toBe(SIBLING_PROPERTY_VALUE)

    await expect
      .poll(async () => page.evaluate((key) => window.localStorage.getItem(key), VIEW_MODE_STORAGE_KEY))
      .toBe('advanced')

    let releasePreferences = () => {}
    const preferencesHeld = new Promise<void>((resolve) => {
      releasePreferences = resolve
    })
    let heldOne = false
    let heldRouteContinued: Promise<void> = Promise.resolve()
    const holdPreferences = async (route: Route) => {
      if (heldOne || route.request().method() !== 'GET') {
        await route.continue()
        return
      }
      heldOne = true
      heldRouteContinued = preferencesHeld.then(() => route.continue())
      await heldRouteContinued
    }
    await page.route('**/api/users/me/preferences', holdPreferences)

    await installFirstPaintRecorder(page)
    await page.reload({ waitUntil: 'commit' })

    await expect(logicalDevices).toBeVisible()
    await expect(viewModeSegment(page, 'Advanced view')).toHaveAttribute('aria-pressed', 'true')
    expect(heldOne, 'the bootstrap preferences GET should have been intercepted').toBe(true)

    const firstPaint = await page.evaluate(() => window.__viewModeFirstPaint)
    expect(firstPaint?.seededCache).toBe('advanced')
    expect(firstPaint?.navSeen, 'first-paint recorder never saw the sidebar render').toBe(true)
    expect(firstPaint?.navHadAdvancedItem, 'first nav render flashed Basic before Advanced').toBe(true)

    releasePreferences()
    await heldRouteContinued
    await page.unroute('**/api/users/me/preferences', holdPreferences)
    await expect(logicalDevices).toBeVisible()
    await expect(devices).toBeVisible()

    await page.evaluate((key) => window.localStorage.removeItem(key), VIEW_MODE_STORAGE_KEY)
    await page.reload({ waitUntil: 'domcontentloaded' })
    await expect(logicalDevices).toBeVisible()
    await expect(viewModeSegment(page, 'Advanced view')).toHaveAttribute('aria-pressed', 'true')
  })
})
