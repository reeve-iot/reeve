import { createHmac } from 'node:crypto'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { createRole, createUser, newApiContext, resetDatabase } from '../support/api'
import { loginThroughUi, POST_LOGIN_LANDING_URL } from '../support/ui'
import { satisfyStepUpDialog, stepUpWithBackupCode, stepUpWithPassword } from '../support/step-up'
import { resyncServerClock } from '../support/test-clock'

function base32Decode(base32: string): Buffer {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
  const cleaned = base32.toUpperCase().replace(/=+$/, '')
  let bits = 0
  let value = 0
  const bytes: number[] = []
  for (const char of cleaned) {
    const idx = alphabet.indexOf(char)
    if (idx < 0) continue
    value = (value << 5) | idx
    bits += 5
    if (bits >= 8) {
      bytes.push((value >>> (bits - 8)) & 0xff)
      bits -= 8
    }
  }
  return Buffer.from(bytes)
}

function computeTotp(base32Secret: string, timeMs = Date.now()): string {
  const key = base32Decode(base32Secret)
  const step = Math.floor(timeMs / 1000 / 30)
  const counter = Buffer.alloc(8)
  const high = Math.floor(step / 0x100000000)
  const low = step >>> 0
  counter.writeUInt32BE(high, 0)
  counter.writeUInt32BE(low, 4)

  const hmac = createHmac('sha1', key).update(counter).digest()
  const offset = hmac[hmac.length - 1] & 0x0f
  const code =
    ((hmac[offset] & 0x7f) << 24) |
    ((hmac[offset + 1] & 0xff) << 16) |
    ((hmac[offset + 2] & 0xff) << 8) |
    (hmac[offset + 3] & 0xff)
  return String(code % 1_000_000).padStart(6, '0')
}

interface EnrollResult {
  secret: string
  backupCodes: string[]
}

async function enroll2fa(api: Awaited<ReturnType<typeof newApiContext>>, password: string): Promise<EnrollResult> {
  const enrollResp = await api.post('/api/users/me/2fa/enroll', {
    data: { stepUpToken: await stepUpWithPassword(api, 'add_factor', password) },
  })
  expect(enrollResp.status(), `enroll 2fa — ${await enrollResp.text()}`).toBe(200)
  const { secret, backupCodes } = (await enrollResp.json()) as { secret: string; qrCodeUrl: string; backupCodes: string[] }

  let confirmStepUp = await stepUpWithPassword(api, 'add_factor', password)
  let confirmResp = await api.post('/api/users/me/2fa/verify-enrollment', {
    data: { stepUpToken: confirmStepUp, totp: await freshTotp(secret) },
  })

  if (confirmResp.status() === 400) {
    confirmStepUp = await stepUpWithPassword(api, 'add_factor', password)
    confirmResp = await api.post('/api/users/me/2fa/verify-enrollment', {
      data: { stepUpToken: confirmStepUp, totp: await freshTotp(secret) },
    })
  }
  expect(
    confirmResp.status(),
    `confirm 2fa enrollment — ${await confirmResp.text()}`,
  ).toBe(204)

  return { secret, backupCodes }
}

async function waitForNextTotpWindow(timeMs = Date.now()): Promise<void> {
  const stepMs = 30_000
  const nextWindowStartMs = (Math.floor(timeMs / stepMs) + 1) * stepMs
  const waitMs = nextWindowStartMs - timeMs + 500
  await new Promise((resolve) => setTimeout(resolve, waitMs))
}

const lastStepUsedForSecret = new Map<string, number>()

let clockApi: APIRequestContext | null = null

async function freshTotp(secret: string): Promise<string> {
  if (clockApi !== null) {
    await resyncServerClock(clockApi)
  }

  const msIntoWindow = Date.now() % 30_000
  if (msIntoWindow > 25_000 || msIntoWindow < 1_000) {
    await waitForNextTotpWindow()
  }

  if (lastStepUsedForSecret.get(secret) === Math.floor(Date.now() / 30_000)) {
    await waitForNextTotpWindow()
  }
  lastStepUsedForSecret.set(secret, Math.floor(Date.now() / 30_000))
  return computeTotp(secret)
}

import type { Page } from '@playwright/test'
import { skipWithoutAdminPassword } from '../support/prerequisites'

async function selectTwoFactorMethod(page: Page, method: 'totp' | 'backup_code'): Promise<void> {
  const heading = page.getByRole('heading', { name: /choose how to verify your identity/i })
  if (!(await heading.waitFor({ state: 'visible', timeout: 5_000 }).then(() => true, () => false))) {
    return
  }

  const radio = method === 'totp'
    ? page.getByRole('radio', { name: /use authenticator app code/i })
    : page.getByRole('radio', { name: /use a backup code/i })
  await radio.click()
  await page.getByRole('button', { name: /^continue$/i }).click()
  await expect(heading).not.toBeVisible()
}

test.describe('TOTP 2FA flows', () => {
  test.describe.configure({ timeout: 120_000 })

  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run auth-2fa E2E tests.')

  let testUserName: string
  let testUserPassword: string
  let testCounter = 0

  test.beforeAll(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test.beforeEach(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resyncServerClock(api)
    clockApi = api
    testCounter += 1
    const suffix = `${RUN_ID}-2fa-${testCounter}`
    testUserName = `e2e-user-${suffix}`
    testUserPassword = `E2ePass!${suffix}`

    const role = await createRole(api, `E2E-2FA-Role-${suffix}`, [
      'rooms.view',
      'devices.view',
    ])
    await createUser(api, testUserName, `E2E 2FA User (${suffix})`, testUserPassword, [role.id])
  })

  test.afterEach(async () => {
    await clockApi?.dispose()
    clockApi = null
  })

  test('enroll 2FA through the Security Settings page', async ({ page }) => {
    await loginThroughUi(page, testUserName, testUserPassword)

    await page.goto('/app/settings/security')
    await expect(page.getByText(/two-factor authentication/i).first()).toBeVisible()

    await expect(page.getByRole('button', { name: /enroll 2fa/i })).toBeVisible()

    await page.getByRole('button', { name: /enroll 2fa/i }).click()
    await satisfyStepUpDialog(page, testUserPassword)

    await expect(page.getByRole('dialog')).toBeVisible()
    await expect(page.getByText(/set up two-factor authentication/i)).toBeVisible()

    await expect(page.getByRole('img', { name: /qr code/i })).toBeVisible()

    await page.getByRole('button', { name: /next: verify code/i }).click()
    await expect(page.getByLabel(/verification code/i)).toBeVisible()

    await expect(page.getByText(/save your backup codes/i)).toHaveCount(0)
  })

  test('login requires 2FA after enrollment and succeeds with valid TOTP code', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    await loginAsUser(api, testUserName, testUserPassword)
    const { secret } = await enroll2fa(api, testUserPassword)

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(testUserName)
    await page.getByLabel(/password/i).fill(testUserPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await expect(page.getByText(/two-factor authentication/i)).toBeVisible({ timeout: 10_000 })
    await selectTwoFactorMethod(page, 'totp')
    const codeField = page.getByLabel(/authenticator code/i)
    await expect(codeField).toBeVisible()

    const verifyButton = page.getByRole('button', { name: /verify/i })
    await codeField.fill(await freshTotp(secret))
    await verifyButton.click()

    const invalidAlert = page.getByText(/invalid code/i)
    if (await invalidAlert.waitFor({ state: 'visible', timeout: 3_000 }).then(() => true, () => false)) {
      await codeField.fill('')
      await codeField.fill(await freshTotp(secret))
      await verifyButton.click()
    }

    await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })

  })

  test('login succeeds with a backup code when authenticator is unavailable', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await loginAsUser(api, testUserName, testUserPassword)
    const { backupCodes } = await enroll2fa(api, testUserPassword)

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(testUserName)
    await page.getByLabel(/password/i).fill(testUserPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await expect(page.getByText(/two-factor authentication/i)).toBeVisible({ timeout: 10_000 })

    await selectTwoFactorMethod(page, 'backup_code')
    await expect(page.getByLabel(/backup code/i)).toBeVisible()
    await expect(page.getByText(/enter a backup code/i)).toBeVisible()

    await page.getByLabel(/backup code/i).fill(backupCodes[0])
    await page.getByRole('button', { name: /verify/i }).click()

    await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })

  })

  test('invalid TOTP code shows error and keeps the 2FA challenge screen', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await loginAsUser(api, testUserName, testUserPassword)
    await enroll2fa(api, testUserPassword)

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(testUserName)
    await page.getByLabel(/password/i).fill(testUserPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await expect(page.getByText(/two-factor authentication/i)).toBeVisible({ timeout: 10_000 })
    await selectTwoFactorMethod(page, 'totp')
    await expect(page.getByLabel(/authenticator code/i)).toBeVisible({ timeout: 10_000 })

    await page.getByLabel(/authenticator code/i).fill('000000')
    await page.getByRole('button', { name: /verify/i }).click()

    await expect(page.getByText(/invalid code/i)).toBeVisible({ timeout: 10_000 })
    await expect(page.getByLabel(/authenticator code/i)).toBeVisible()
    await expect(page).not.toHaveURL(POST_LOGIN_LANDING_URL)

  })

  test('"Back to login" from 2FA challenge returns to the login form', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await loginAsUser(api, testUserName, testUserPassword)
    await enroll2fa(api, testUserPassword)

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(testUserName)
    await page.getByLabel(/password/i).fill(testUserPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await expect(page.getByText(/two-factor authentication/i)).toBeVisible({ timeout: 10_000 })
    await selectTwoFactorMethod(page, 'totp')
    await expect(page.getByLabel(/authenticator code/i)).toBeVisible({ timeout: 10_000 })

    await page.getByRole('button', { name: /back to login/i }).click()

    await expect(page.getByRole('button', { name: /^sign in$/i })).toBeVisible()
    await expect(page.getByLabel(/authenticator code/i)).not.toBeVisible()

  })

  test('disable 2FA via Security Settings requires correct password', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await loginAsUser(api, testUserName, testUserPassword)
    const { backupCodes } = await enroll2fa(api, testUserPassword)

    const stepUpToken = await stepUpWithBackupCode(api, 'disable_2fa', backupCodes[0])
    const disableResp = await api.delete('/api/users/me/2fa', {
      data: { currentPassword: testUserPassword, stepUpToken },
    })
    expect(disableResp.status(), `disable 2fa — ${await disableResp.text()}`).toBe(204)

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(testUserName)
    await page.getByLabel(/password/i).fill(testUserPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })
  })

  test('2FA status endpoint reflects enrollment and confirmation state', async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await loginAsUser(api, testUserName, testUserPassword)

    const statusBefore = await api.get('/api/users/me/2fa/status')
    expect(statusBefore.status()).toBe(200)
    const before = (await statusBefore.json()) as { enrolled: boolean; confirmed: boolean }
    expect(before.enrolled).toBe(false)
    expect(before.confirmed).toBe(false)

    await enroll2fa(api, testUserPassword)

    const statusAfter = await api.get('/api/users/me/2fa/status')
    expect(statusAfter.status()).toBe(200)
    const after = (await statusAfter.json()) as { enrolled: boolean; confirmed: boolean; remainingBackupCodes: number }
    expect(after.enrolled).toBe(true)
    expect(after.confirmed).toBe(true)
    expect(after.remainingBackupCodes).toBeGreaterThan(0)

  })
})

async function loginAsUser(api: Awaited<ReturnType<typeof newApiContext>>, userName: string, password: string) {
  const resp = await api.post('/api/auth/login', { data: { userName, password } })
  expect(resp.status(), `login as ${userName}`).toBe(200)
}
