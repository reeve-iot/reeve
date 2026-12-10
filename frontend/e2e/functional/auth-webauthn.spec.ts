import { expect, test, type CDPSession, type Page } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { newApiContext, createUser, createRole } from '../support/api'
import { loginThroughUi, POST_LOGIN_LANDING_URL, signOut } from '../support/ui'
import { satisfyStepUpDialog } from '../support/step-up'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

type AuthenticatorId = string

async function enableVirtualAuthenticator(cdp: CDPSession): Promise<AuthenticatorId> {
  await cdp.send('WebAuthn.enable', { enableUI: false })
  const result = await cdp.send('WebAuthn.addVirtualAuthenticator', {
    options: {
      protocol: 'ctap2',
      ctap2Version: 'ctap2_1',
      transport: 'internal',
      hasResidentKey: true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  })
  return result.authenticatorId
}

async function disableVirtualAuthenticator(cdp: CDPSession, authenticatorId: AuthenticatorId) {
  try {
    await cdp.send('WebAuthn.removeVirtualAuthenticator', { authenticatorId })
    await cdp.send('WebAuthn.disable')
  } catch {
  }
}

async function loginViaWebAuthnMethodChooser(page: Page, userName: string, password: string) {
  await page.goto('/login')
  await page.getByLabel(/user name/i).fill(userName)
  await page.getByLabel(/password/i).fill(password)
  await page.getByRole('button', { name: /^sign in$/i }).click()

  const webAuthnRadio = page.getByRole('radio', { name: /authenticate with security key/i })
  if (await webAuthnRadio.waitFor({ state: 'visible', timeout: 3_000 }).then(() => true, () => false)) {
    await webAuthnRadio.click()
    await page.getByRole('button', { name: /continue/i }).click()
  }

  await page.waitForURL(POST_LOGIN_LANDING_URL, { timeout: 30_000 })
}

async function satisfyPasskeyStepUpDialog(page: Page) {
  const dialog = page.getByRole('dialog', { name: /confirm it.s you/i })
  if (!(await dialog.waitFor({ state: 'visible', timeout: 10_000 }).then(() => true, () => false))) {
    return
  }
  await dialog.getByRole('button', { name: /use your passkey/i }).click()
  await expect(dialog).toBeHidden({ timeout: 20_000 })
}

async function acknowledgeBackupCodes(page: Page) {
  const dialog = page.getByRole('dialog', { name: /save your backup codes/i })
  if (!(await dialog.waitFor({ state: 'visible', timeout: 15_000 }).then(() => true, () => false))) {
    return
  }
  await dialog.getByRole('checkbox', { name: /i have saved these backup codes/i }).check()
  await dialog.getByRole('button', { name: /^done$/i }).click()
  await expect(dialog).toBeHidden({ timeout: 15_000 })
}

test.use({ baseURL: 'http://localhost:5173' })

test.describe.configure({ timeout: 180_000 })

test.describe('WebAuthn FIDO2 flows', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run WebAuthn E2E tests.')

  let testUserName: string
  let testUserPassword: string

  test.beforeAll(async ({ request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    const suffix = `${RUN_ID}-wauthn`
    testUserPassword = `WebAuthnE2E!${suffix}`

    const role = await createRole(api, `webauthn-role-${suffix}`, [
      'rooms.view',
      'devices.view',
    ])

    const user = await createUser(api, `wauthn-user-${suffix}`, `WebAuthn User ${suffix}`, testUserPassword, [role.id])
    testUserName = user.userName
  })

  test('enrol credential, login via WebAuthn, revoke, login falls back to dashboard', async ({ page, context }) => {
    const cdp: CDPSession = await context.newCDPSession(page)
    let authenticatorId: AuthenticatorId | null = null

    try {
      authenticatorId = await enableVirtualAuthenticator(cdp)

      await loginThroughUi(page, testUserName, testUserPassword)
      await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })

      await page.goto('/app/settings/security', { waitUntil: 'domcontentloaded' })
      await page.getByRole('tab', { name: /security keys/i }).click()
      await expect(page.getByText(/security keys \(webauthn\)/i)).toBeVisible({ timeout: 10_000 })

      await expect(page.getByText(/no security keys registered yet/i)).toBeVisible({ timeout: 10_000 })

      await page.getByRole('button', { name: /add security key/i }).click()

      await satisfyStepUpDialog(page, testUserPassword)

      const dialog = page.getByRole('dialog')
      await expect(dialog).toBeVisible({ timeout: 10_000 })

      const nameInput = dialog.getByLabel(/name/i).first()
      await nameInput.fill('E2E Virtual Key')

      await dialog.getByRole('button', { name: /^add security key$/i }).click()

      await acknowledgeBackupCodes(page)

      await expect(dialog).not.toBeVisible({ timeout: 20_000 })

      await expect(page.getByText('E2E Virtual Key')).toBeVisible({ timeout: 10_000 })

      await signOut(page)

      await loginViaWebAuthnMethodChooser(page, testUserName, testUserPassword)
      await expect(page).toHaveURL(POST_LOGIN_LANDING_URL, { timeout: 30_000 })

      await page.goto('/app/settings/security', { waitUntil: 'domcontentloaded' })
      await page.getByRole('tab', { name: /security keys/i }).click()
      await expect(page.getByText('E2E Virtual Key')).toBeVisible({ timeout: 10_000 })

      await page.getByRole('button', { name: /revoke e2e virtual key/i }).click()

      const revokeDialog = page.getByRole('dialog', { name: /revoke security key/i })
      await expect(revokeDialog).toBeVisible({ timeout: 10_000 })

      await revokeDialog.getByLabel(/current password/i).fill(testUserPassword)
      await revokeDialog.getByRole('button', { name: /^revoke$/i }).click()

      await satisfyPasskeyStepUpDialog(page)

      await expect(revokeDialog).not.toBeVisible({ timeout: 15_000 })

      await expect(page.getByText(/no security keys registered yet/i)).toBeVisible({ timeout: 10_000 })

      await signOut(page)

      await page.goto('/login')
      await page.getByLabel(/user name/i).fill(testUserName)
      await page.getByLabel(/password/i).fill(testUserPassword)
      await page.getByRole('button', { name: /^sign in$/i }).click()

      await page.waitForURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })
      await expect(page).toHaveURL(POST_LOGIN_LANDING_URL)

      await expect(page.getByText(/choose how to verify your identity/i)).toHaveCount(0)
      await expect(page.getByRole('radio', { name: /authenticate with security key/i })).toHaveCount(0)
    } finally {
      if (authenticatorId) {
        await disableVirtualAuthenticator(cdp, authenticatorId)
      }
    }
  })

  test('user with no WebAuthn credentials logs in without method chooser', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-no-wauthn`
    const plainPassword = `PlainLogin!${suffix}`

    const role = await createRole(api, `plain-role-${suffix}`, [
      'rooms.view',
      'devices.view',
    ])
    const plainUser = await createUser(api, `plain-user-${suffix}`, `Plain User ${suffix}`, plainPassword, [role.id])

    await page.goto('/login')
    await page.getByLabel(/user name/i).fill(plainUser.userName)
    await page.getByLabel(/password/i).fill(plainPassword)
    await page.getByRole('button', { name: /^sign in$/i }).click()

    await page.waitForURL(POST_LOGIN_LANDING_URL, { timeout: 15_000 })
    await expect(page).toHaveURL(POST_LOGIN_LANDING_URL)

    await expect(page.getByText(/choose how to verify your identity/i)).toHaveCount(0)
    await expect(page.getByRole('radio', { name: /authenticate with security key/i })).toHaveCount(0)

    await page.goto('/app/settings/security', { waitUntil: 'domcontentloaded' })
    await page.getByRole('tab', { name: /security keys/i }).click()
    await expect(page.getByText(/no security keys registered yet/i)).toBeVisible({ timeout: 10_000 })
  })
})
