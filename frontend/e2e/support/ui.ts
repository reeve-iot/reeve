import { expect, type Locator, type Page } from '@playwright/test'
import { ADMIN_USERNAME } from './env'
import { isBootstrapAdmin, rememberAdminPassword, resolveLoginCandidates, resolveNextBootstrapPassword } from './bootstrap-credentials'

export const START_GREETING = /^Good (morning|afternoon|evening|night)$/

export const POST_LOGIN_LANDING_URL = /\/app(\/dashboard)?(?:[?#]|$)/

export interface LoginThroughUiOptions {
  dismissOnboarding?: boolean

  view?: 'advanced' | 'basic'
}

async function gotoLoginAndAwaitForm(page: Page): Promise<void> {
  let lastError: unknown
  for (let attempt = 0; attempt < 3; attempt += 1) {
    try {
      if (attempt === 0) {
        await page.goto('/login', { waitUntil: 'domcontentloaded', timeout: 20_000 })
      } else {
        await page.reload({ waitUntil: 'domcontentloaded', timeout: 20_000 })
      }
      await page.getByLabel(/user name/i).first().waitFor({ state: 'visible', timeout: 20_000 })
      await page.getByLabel(/password/i).first().waitFor({ state: 'visible', timeout: 5_000 })
      return
    } catch (error) {
      lastError = error
      console.warn(`loginThroughUi: login form not ready on attempt ${attempt + 1}/3: ${String(error)}`)
    }
  }
  throw new Error(`Login form never became ready after 3 attempts. Last error: ${String(lastError)}`)
}

async function changeBootstrapPasswordThroughUi(page: Page, userName: string, candidate: string): Promise<void> {
  if (!isBootstrapAdmin(userName)) {
    throw new Error(`User ${userName} requires password change and cannot continue through bootstrap flow.`)
  }

  const nextPassword = resolveNextBootstrapPassword(candidate)
  await page.getByLabel(/current password/i).fill(candidate)
  await page.getByLabel(/^new password$/i).fill(nextPassword)
  await page.getByLabel(/^confirm new password$/i).fill(nextPassword)
  await page.getByRole('button', { name: /change password and continue/i }).click()
  await expect(page).toHaveURL(POST_LOGIN_LANDING_URL)
  rememberAdminPassword(nextPassword)
}

async function settleAfterLogin(page: Page, dismissOnboarding: boolean, view: 'advanced' | 'basic'): Promise<void> {
  if (dismissOnboarding) {
    await dismissOnboardingIfPresent(page)
  }
  if (view === 'advanced' && dismissOnboarding) {
    await switchToAdvancedViewIfOffered(page)
  }
}

export async function loginThroughUi(
  page: Page,
  userName = ADMIN_USERNAME,
  password?: string,
  options: LoginThroughUiOptions = {},
) {
  const dismissOnboarding = options.dismissOnboarding ?? true
  const view = options.view ?? 'advanced'
  const passwordCandidates = resolveLoginCandidates(userName, password)
  if (passwordCandidates.length === 0) {
    throw new Error('E2E_ADMIN_PASSWORD is required for UI E2E tests.')
  }

  for (const candidate of passwordCandidates) {
    await gotoLoginAndAwaitForm(page)
    await page.getByLabel(/user name/i).fill(userName)
    await page.getByLabel(/password/i).fill(candidate)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    const loginResult = await waitForPostLoginState(page)

    if (loginResult === 'locked') {
      throw new Error(
        `${userName} is LOCKED OUT, not misconfigured — the account refused a candidate with "Account locked". `
        + 'Reset the database (POST /api/test/reset) to clear it.',
      )
    }

    if (loginResult === 'failed') {
      continue
    }

    if (loginResult === 'change-password') {
      await changeBootstrapPasswordThroughUi(page, userName, candidate)
      await settleAfterLogin(page, dismissOnboarding, view)
      return
    }

    await expect(page).toHaveURL(POST_LOGIN_LANDING_URL)
    if (isBootstrapAdmin(userName)) {
      rememberAdminPassword(candidate)
    }
    await settleAfterLogin(page, dismissOnboarding, view)
    return
  }

  throw new Error(`Unable to log in as ${userName} with available credential candidates.`)
}

async function dismissOnboardingIfPresent(page: Page): Promise<void> {
  const response = await page.request.post('/api/users/me/onboarding/skip', {
    data: {},
    failOnStatusCode: false,
  })
  if (!response.ok()) {
    return
  }
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page
    .getByRole('dialog')
    .filter({ hasText: /welcome to reeve/i })
    .first()
    .waitFor({ state: 'hidden', timeout: 5000 })
    .catch(() => {})
}

export async function switchToAdvancedView(page: Page): Promise<void> {
  const advanced = page.getByRole('button', { name: 'Advanced view' }).filter({ visible: true })
  await advanced.waitFor({ state: 'visible', timeout: 15_000 })

  if ((await advanced.getAttribute('aria-pressed')) === 'true') return

  const persisted = page
    .waitForResponse(
      (response) =>
        response.url().includes('/api/users/me/preferences') &&
        response.request().method() === 'PUT',
      { timeout: 15_000 },
    )
    .catch(() => null)

  await advanced.click()
  await expect(advanced).toHaveAttribute('aria-pressed', 'true')
  await persisted
}

async function switchToAdvancedViewIfOffered(page: Page): Promise<void> {
  const advanced = page.getByRole('button', { name: 'Advanced view' }).filter({ visible: true })

  try {
    await advanced.waitFor({ state: 'visible', timeout: 3_000 })
  } catch {
    return
  }

  await switchToAdvancedView(page)
}

export async function signOut(page: Page) {
  await page.getByRole('button', { name: /sign out/i }).click({ timeout: 10_000 })
  await expect(page).toHaveURL(/\/login/, { timeout: 10_000 })
}

export async function openNav(page: Page, name: string | RegExp) {
  await page.getByRole('link', { name }).click()
}

export async function chooseMuiOption(page: Page, field: Locator, optionName: string | RegExp) {
  await field.click()
  await page.getByRole('option', { name: optionName }).click()
}

export async function chooseNativeOption(field: Locator, label: string) {
  await field.selectOption({ label })
}

export async function fillDialogText(dialog: Locator, label: string | RegExp, value: string) {
  await dialog.getByLabel(label).fill(value)
}

export async function waitForVisibleText(page: Page, text: string | RegExp) {
  await expect(page.getByText(text).first()).toBeVisible()
}

export async function getRealtimeDiagnostics(page: Page) {
  return page.evaluate(() => {
    const diagnosticsWindow = window as Window & {
      signalrConnected?: boolean
      __signalrDiag?: unknown
    }

    return {
      signalrConnected: diagnosticsWindow.signalrConnected ?? null,
      signalrDiag: diagnosticsWindow.__signalrDiag ?? null,
      url: window.location.href,
    }
  })
}

export async function waitForSignalR(page: Page, timeoutMs = 15000) {
  try {
    await page.waitForFunction(() => {
      const diagnosticsWindow = window as Window & { signalrConnected?: boolean }
      return diagnosticsWindow.signalrConnected === true
    }, { timeout: timeoutMs })
  } catch {
    const diagnostics = await getRealtimeDiagnostics(page)
    throw new Error(`Timed out waiting for SignalR connection. Diagnostics: ${JSON.stringify(diagnostics)}`)
  }
}

export async function waitForSignalRStable(page: Page, stableMs = 1000, timeoutMs = 20000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    await waitForSignalR(page, Math.max(1000, deadline - Date.now()))
    await page.waitForTimeout(stableMs)
    const stillConnected = await page.evaluate(() => {
      const win = window as Window & { signalrConnected?: boolean }
      return win.signalrConnected === true
    })
    if (stillConnected) {
      return
    }
  }
  const diagnostics = await getRealtimeDiagnostics(page)
  throw new Error(`SignalR never stayed connected for ${stableMs}ms within ${timeoutMs}ms. Diagnostics: ${JSON.stringify(diagnostics)}`)
}

export async function gotoPhysicalDeviceInventory(page: Page): Promise<void> {
  await page.goto('/app/devices', { waitUntil: 'domcontentloaded' })
  await page.getByRole('heading', { level: 1, name: 'Physical devices' }).waitFor()
}

export async function gotoLogicalDeviceDetail(page: Page, deviceId: string): Promise<void> {
  await page.goto(`/app/logical-devices/${deviceId}`, { waitUntil: 'domcontentloaded' })
  await page.getByRole('tab', { name: /^Sources · \d+$/ }).waitFor({ timeout: 30_000 })
}

export async function submitNewPluginInstanceForm(page: Page): Promise<void> {
  const createButton = page.getByRole('button', { name: 'Create instance' })
  const nextButton = page.getByRole('button', { name: 'Next', exact: true })

  await expect(createButton.or(nextButton).first()).toBeVisible({ timeout: 15_000 })

  if (await createButton.isVisible()) {
    await createButton.click()
    return
  }

  await nextButton.click()
  const grantButton = page.getByRole('button', { name: 'Add & grant' })
  await expect(grantButton).toBeVisible({ timeout: 15_000 })
  await grantButton.click()
}

export async function openBlueprintDetails(page: Page, name: string): Promise<void> {
  await page
    .locator('.MuiCard-root')
    .filter({ has: page.getByText(name, { exact: true }) })
    .getByRole('button', { name: 'Details' })
    .click()
}

async function waitForPostLoginState(page: Page): Promise<'landing' | 'change-password' | 'failed' | 'locked'> {
  const outcome = await Promise.any([
    page.waitForURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 }).then(() => 'landing' as const),
    page.waitForURL(/\/change-password/, { timeout: 15_000 }).then(() => 'change-password' as const),
    page.getByText(/sign-in failed/i).first().waitFor({ timeout: 15_000 }).then(() => 'failed' as const),
  ])

  if (outcome !== 'failed') {
    return outcome
  }

  const locked = await page.getByText(/account locked/i).first().isVisible().catch(() => false)
  return locked ? 'locked' : 'failed'
}
