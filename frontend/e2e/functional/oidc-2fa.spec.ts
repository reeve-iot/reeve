import { createHmac, randomBytes } from 'node:crypto'
import type { APIRequestContext, Page } from '@playwright/test'
import { expect, test } from '@playwright/test'
import { APP_BASE_URL, RUN_ID, SESSION_COOKIE_NAME, TWO_FA_BINDING_STORAGE_KEY } from '../support/env'
import { createRole, createUser, newApiContext, resetDatabase } from '../support/api'
import { POST_LOGIN_LANDING_URL } from '../support/ui'
import { stepUpWithPassword } from '../support/step-up'
import { resyncServerClock } from '../support/test-clock'
import { skipWithoutAdminPassword } from '../support/prerequisites'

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

async function waitForNextTotpWindow(timeMs = Date.now()): Promise<void> {
  const stepMs = 30_000
  const nextWindowStartMs = (Math.floor(timeMs / stepMs) + 1) * stepMs
  await new Promise((resolve) => setTimeout(resolve, nextWindowStartMs - timeMs + 500))
}

let clockApi: APIRequestContext | null = null

async function freshTotp(secret: string): Promise<string> {
  if (clockApi !== null) {
    await resyncServerClock(clockApi)
  }

  const msIntoWindow = Date.now() % 30_000
  if (msIntoWindow > 25_000 || msIntoWindow < 1_000) {
    await waitForNextTotpWindow()
  }
  return computeTotp(secret)
}

async function seedBindingVerifier(page: Page): Promise<string> {
  const verifier = randomBytes(32).toString('base64url')
  await page.addInitScript(
    ([key, value]) => {
      window.localStorage.setItem(key, JSON.stringify({ verifier: value, at: Date.now() }))
    },
    [TWO_FA_BINDING_STORAGE_KEY, verifier] as const,
  )
  return verifier
}

interface EnrolledChallenge {
  secret: string
  backupCodes: string[]
  challengeToken: string
  availableMethods: string[]
}

async function enrolAndChallenge(
  api: APIRequestContext,
  userName: string,
  password: string,
  bindingVerifier: string,
): Promise<EnrolledChallenge> {
  const loginResponse = await api.post('/api/auth/login', { data: { userName, password } })
  expect(loginResponse.status(), `login as ${userName}`).toBe(200)

  const enrollResponse = await api.post('/api/users/me/2fa/enroll', {
    data: { stepUpToken: await stepUpWithPassword(api, 'add_factor', password) },
  })
  expect(enrollResponse.status(), `enroll 2fa — ${await enrollResponse.text()}`).toBe(200)
  const { secret, backupCodes } = (await enrollResponse.json()) as { secret: string; backupCodes: string[] }

  let confirmStepUp = await stepUpWithPassword(api, 'add_factor', password)
  let confirmResponse = await api.post('/api/users/me/2fa/verify-enrollment', {
    data: { stepUpToken: confirmStepUp, totp: await freshTotp(secret) },
  })

  if (confirmResponse.status() === 400) {
    await waitForNextTotpWindow()
    confirmStepUp = await stepUpWithPassword(api, 'add_factor', password)
    confirmResponse = await api.post('/api/users/me/2fa/verify-enrollment', {
      data: { stepUpToken: confirmStepUp, totp: await freshTotp(secret) },
    })
  }

  expect(
    confirmResponse.status(),
    `confirm 2fa enrolment — ${await confirmResponse.text()}`,
  ).toBe(204)

  await waitForNextTotpWindow()

  const challengeResponse = await api.post('/api/auth/login', {
    data: { userName, password, bindingVerifier },
  })
  expect(challengeResponse.status(), 'login now answers with a 2FA challenge').toBe(200)
  const challenge = (await challengeResponse.json()) as {
    requires2Fa: boolean
    challengeToken: string | null
    availableMethods: string[] | null
  }
  expect(challenge.requires2Fa, 'an enrolled user must be challenged').toBe(true)
  expect(challenge.challengeToken, 'the challenge must carry a token').toBeTruthy()
  expect(challenge.availableMethods).toEqual(expect.arrayContaining(['totp', 'backup_code']))

  return {
    secret,
    backupCodes,
    challengeToken: challenge.challengeToken!,
    availableMethods: challenge.availableMethods!,
  }
}

test.describe('OIDC sign-in with a second factor', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the OIDC + 2FA e2e test.')

  let testCounter = 0
  let testUserName: string
  let testUserPassword: string

  test.beforeAll(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)
    await api.dispose()
  })

  test.beforeEach(async ({ request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    await resyncServerClock(api)
    clockApi = api
    testCounter += 1
    const suffix = `${RUN_ID}-oidc2fa-${testCounter}-r${testInfo.retry}`
    testUserName = `e2e-user-${suffix}`
    testUserPassword = `E2ePass!${suffix}`

    const role = await createRole(api, `E2E-OIDC-2FA-Role-${suffix}`, ['rooms.view', 'devices.view'])
    await createUser(api, testUserName, `E2E OIDC 2FA User (${suffix})`, testUserPassword, [role.id])
  })

  test.afterEach(async () => {
    await clockApi?.dispose()
    clockApi = null
  })

  test('a federated callback that requires TOTP completes and issues a session', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    try {
      const bindingVerifier = await seedBindingVerifier(page)
      const challenge = await enrolAndChallenge(api, testUserName, testUserPassword, bindingVerifier)
      const secret = challenge.secret

      await page.route('**/api/auth/oidc/callback*', (route) =>
        route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: challenge.challengeToken,
            user: null,
            availableMethods: challenge.availableMethods,
          }),
        }),
      )

      await page.goto('/oidc/callback?code=e2e-authcode&state=e2e-state')

      await expect(page.getByRole('heading', { name: /choose how to verify your identity/i })).toBeVisible({
        timeout: 15_000,
      })
      await page.getByRole('radio', { name: /use authenticator app code/i }).click()
      await page.getByRole('button', { name: /^continue$/i }).click()

      const codeField = page.getByLabel(/authenticator code/i)
      await expect(codeField).toBeVisible()
      await codeField.fill(await freshTotp(secret))
      await page.getByRole('button', { name: /^verify$/i }).click()

      await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })

      const cookies = await page.context().cookies()
      expect(
        cookies.some((cookie) => cookie.name === SESSION_COOKIE_NAME),
        `${SESSION_COOKIE_NAME} must be set by the real /api/auth/2fa/verify response`,
      ).toBe(true)

      const serverSession = await page.request.get('/api/users/me/2fa/status')
      expect(serverSession.status(), 'the rv_session cookie must be accepted by the server').toBe(200)
    } finally {
      await api.dispose()
    }
  })

  test('a challenge handed over in the login query string completes', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    try {
      const bindingVerifier = await seedBindingVerifier(page)
      const challenge = await enrolAndChallenge(api, testUserName, testUserPassword, bindingVerifier)

      const handoff = new URLSearchParams()
      handoff.set('challengeToken', challenge.challengeToken)
      for (const method of challenge.availableMethods) {
        handoff.append('method', method)
      }

      await page.goto(`/login?${handoff.toString()}`)

      await expect(page.getByRole('heading', { name: /choose how to verify your identity/i })).toBeVisible({
        timeout: 15_000,
      })
      await page.getByRole('radio', { name: /use authenticator app code/i }).click()
      await page.getByRole('button', { name: /^continue$/i }).click()

      const codeField = page.getByLabel(/authenticator code/i)
      await expect(codeField).toBeVisible()
      await codeField.fill(await freshTotp(challenge.secret))
      await page.getByRole('button', { name: /^verify$/i }).click()

      await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })

      const cookies = await page.context().cookies()
      expect(
        cookies.some((cookie) => cookie.name === SESSION_COOKIE_NAME),
        `${SESSION_COOKIE_NAME} must be set by the real /api/auth/2fa/verify response`,
      ).toBe(true)
    } finally {
      await api.dispose()
    }
  })

  test('the same handoff URL in a different browser cannot mint a session', async ({ page, browser, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    const victim = await browser.newContext({ baseURL: APP_BASE_URL, ignoreHTTPSErrors: true })
    const victimPage = await victim.newPage()

    try {
      const attackerVerifier = await seedBindingVerifier(page)
      const challenge = await enrolAndChallenge(api, testUserName, testUserPassword, attackerVerifier)

      const handoff = new URLSearchParams()
      handoff.set('challengeToken', challenge.challengeToken)
      for (const method of challenge.availableMethods) {
        handoff.append('method', method)
      }

      await victimPage.goto(`/login?${handoff.toString()}`)

      expect(
        await victimPage.evaluate((key) => window.localStorage.getItem(key), TWO_FA_BINDING_STORAGE_KEY),
        'the victim context must genuinely hold no verifier — otherwise this test proves nothing',
      ).toBeNull()

      await expect(victimPage.getByRole('heading', { name: /choose how to verify your identity/i })).toBeVisible({
        timeout: 15_000,
      })
      await victimPage.getByRole('radio', { name: /use authenticator app code/i }).click()
      await victimPage.getByRole('button', { name: /^continue$/i }).click()
      await victimPage.getByLabel(/authenticator code/i).fill(await freshTotp(challenge.secret))
      await victimPage.getByRole('button', { name: /^verify$/i }).click()

      await expect(victimPage.getByText(/2fa challenge has expired\. please log in again/i)).toBeVisible({
        timeout: 15_000,
      })
      await expect(victimPage.getByRole('button', { name: /^verify$/i })).toBeDisabled()

      expect(new URL(victimPage.url()).pathname, 'the victim must not be navigated into the app').toBe('/login')

      const cookies = await victim.cookies()
      expect(
        cookies.some((cookie) => cookie.name === SESSION_COOKIE_NAME),
        `no ${SESSION_COOKIE_NAME} may be issued in a browser that did not start this sign-in`,
      ).toBe(false)
      const victimSession = await victimPage.request.get('/api/users/me/2fa/status')
      expect(victimSession.status(), 'the victim browser must hold no session the server honours').toBe(401)

      const stillGood = await page.request.post('/api/auth/2fa/verify', {
        data: {
          challengeToken: challenge.challengeToken,
          backupCode: challenge.backupCodes[0],
          bindingVerifier: attackerVerifier,
        },
      })
      expect(
        stillGood.status(),
        `a foreign-browser refusal must cost the owner nothing — ${await stillGood.text()}`,
      ).toBe(200)
    } finally {
      await victim.close()
      await api.dispose()
    }
  })
})
