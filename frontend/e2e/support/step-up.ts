import { expect, type APIRequestContext, type Page } from '@playwright/test'

export type StepUpPurpose =
  | 'add_factor'
  | 'disable_2fa'
  | 'regenerate_backup_codes'
  | 'revoke_credential'
  | 'create_password'

function newBindingVerifier() {
  return `e2e-binding-${crypto.randomUUID()}`
}

async function begin(api: APIRequestContext, purpose: StepUpPurpose, bindingVerifier: string) {
  const response = await api.post('/api/users/me/step-up/begin', { data: { purpose, bindingVerifier } })
  expect(response.status(), `step-up begin (${purpose}) — ${await response.text()}`).toBe(200)
  return (await response.json()) as { challengeToken: string; availableMethods: string[]; noMethodsReason?: string }
}

export async function stepUpWithPassword(
  api: APIRequestContext,
  purpose: StepUpPurpose,
  password: string,
): Promise<string> {
  const bindingVerifier = newBindingVerifier()
  const { challengeToken } = await begin(api, purpose, bindingVerifier)

  const response = await api.post('/api/users/me/step-up/verify-password', {
    data: { challengeToken, bindingVerifier, password },
  })
  expect(response.status(), `step-up verify-password (${purpose}) — ${await response.text()}`).toBe(200)
  return ((await response.json()) as { stepUpToken: string }).stepUpToken
}

export async function stepUpWithTotp(
  api: APIRequestContext,
  purpose: StepUpPurpose,
  totp: () => Promise<string>,
): Promise<string> {
  const code = await totp()
  const bindingVerifier = newBindingVerifier()
  const { challengeToken } = await begin(api, purpose, bindingVerifier)

  const response = await api.post('/api/users/me/step-up/verify', {
    data: { challengeToken, bindingVerifier, totp: code },
  })
  expect(response.status(), `step-up verify totp (${purpose}) — ${await response.text()}`).toBe(200)
  return ((await response.json()) as { stepUpToken: string }).stepUpToken
}

export async function satisfyStepUpDialog(page: Page, password: string) {
  const dialog = page.getByRole('dialog', { name: /confirm it.s you/i })
  if (!(await dialog.waitFor({ state: 'visible', timeout: 5_000 }).then(() => true, () => false))) {
    return
  }
  await dialog.getByLabel(/account password/i).fill(password)
  await dialog.getByRole('button', { name: /^confirm$/i }).click()
  await expect(dialog).toBeHidden({ timeout: 15_000 })
}

export async function stepUpWithBackupCode(
  api: APIRequestContext,
  purpose: StepUpPurpose,
  backupCode: string,
): Promise<string> {
  const bindingVerifier = newBindingVerifier()
  const { challengeToken } = await begin(api, purpose, bindingVerifier)

  const response = await api.post('/api/users/me/step-up/verify', {
    data: { challengeToken, bindingVerifier, backupCode },
  })
  expect(response.status(), `step-up verify backup code (${purpose}) — ${await response.text()}`).toBe(200)
  return ((await response.json()) as { stepUpToken: string }).stepUpToken
}
