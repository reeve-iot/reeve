import { expect, test, request as playwrightRequest } from '@playwright/test'
import { API_BASE_URL, RUN_ID } from '../support/env'
import { newApiContext, createUser } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

test.describe('Personal Access Token Lifecycle', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run PAT E2E tests.')

  test('PAT creation, usage, and revocation flow', async ({ page, request: baseRequest, context }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-pat`
    await resetDatabase(api)

    await context.grantPermissions(['clipboard-read', 'clipboard-write'])

    const observedLogText: string[] = []
    page.on('console', (msg) => {
      observedLogText.push(`[console:${msg.type()}] ${msg.text()}`)
    })
    page.on('response', async (response) => {
      const contentType = response.headers()['content-type'] ?? ''
      if (!contentType.includes('json') && !contentType.includes('text')) return
      try {
        const body = await response.text()
        observedLogText.push(`[response:${response.status()}:${response.url()}] ${body.slice(0, 4000)}`)
      } catch {
      }
    })

    const testUser = await createUser(api, `pat-user-${suffix}`, `PAT User ${suffix}`, `pat-user-${suffix}!`, [])

    await loginThroughUi(page, testUser.userName, `pat-user-${suffix}!`)

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })
    await expect(page.getByRole('heading', { name: /api tokens/i })).toBeVisible()

    const createButton = page.getByRole('button', { name: /create token|new token/i })
    await expect(createButton).toBeVisible()
    await createButton.click()

    const nameInput = page.getByLabel(/token name|name/i)
    await expect(nameInput).toBeVisible()
    await nameInput.fill('ci-token')

    const submitButton = page.getByRole('button', { name: /create|generate|submit/i }).first()
    await submitButton.click()

    const tokenDisplay = page.getByTestId('token-value')
    await expect(tokenDisplay).toBeVisible({ timeout: 10_000 })

    const rawToken = (await tokenDisplay.inputValue()).trim()

    expect(rawToken).toMatch(/^pat_/)
    expect(rawToken).toHaveLength(47)

    const copyButton = page.getByRole('button', { name: /copy/i })
    if (await copyButton.isVisible()) {
      await copyButton.click()
      await expect(page.getByText(/copied/i)).toBeVisible()
    }

    const closeButton = page.getByRole('button', { name: /^i have saved the token$|close|done|ok/i }).last()
    await closeButton.click()

    const patClient = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      extraHTTPHeaders: { Authorization: `Bearer ${rawToken}` },
    })
    const devicesResponse = await patClient.get('/api/devices')
    expect(devicesResponse.ok()).toBeTruthy()
    await patClient.dispose()

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })

    const tokenRow = page.locator('tr, [class*="token-item"], [class*="token-row"]').filter({ hasText: /ci-token/ }).first()
    await expect(tokenRow).toBeVisible()

    const revokeButton = tokenRow.getByRole('button', { name: /revoke|delete|remove/i })
    await expect(revokeButton).toBeVisible()
    await revokeButton.click()

    const confirmButton = page.getByRole('button', { name: /confirm|yes|revoke/i }).last()
    await expect(confirmButton).toBeVisible()
    await confirmButton.click()

    await expect(tokenRow).toContainText(/revoked|inactive/i)

    const revokedClient = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      extraHTTPHeaders: { Authorization: `Bearer ${rawToken}` },
    })
    const revokedResponse = await revokedClient.get('/api/devices')
    expect(revokedResponse.status()).toBe(401)
    await revokedClient.dispose()

    const createResponseEntries = observedLogText.filter((line) =>
      line.includes('/api/users/me/tokens') && line.startsWith('[response:201:')
    )
    const otherEntries = observedLogText.filter((line) => !createResponseEntries.includes(line))
    const leakingEntries = otherEntries.filter((line) => line.includes(rawToken))
    expect(
      leakingEntries,
      `Raw PAT leaked outside the issuance response body: ${leakingEntries.slice(0, 3).join('\n')}`
    ).toEqual([])

    const auditResponse = await page.request.fetch('/api/admin/audit?actionPrefix=auth.pat&pageSize=50')
    if (auditResponse.ok()) {
      const auditText = await auditResponse.text()
      expect(auditText).not.toContain(rawToken)
    }

    await api.dispose()
  })

  test('Token is shown only once in creation dialog', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-pat-once`
    await resetDatabase(api)

    const testUser = await createUser(api, `pat-once-${suffix}`, `PAT Once ${suffix}`, `pat-once-${suffix}!`, [])
    await loginThroughUi(page, testUser.userName, `pat-once-${suffix}!`)

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })
    const createButton = page.getByRole('button', { name: /create token|new token/i })
    await createButton.click()

    const nameInput = page.getByLabel(/token name|name/i)
    await nameInput.fill('display-once-token')

    const submitButton = page.getByRole('button', { name: /create|generate|submit/i }).first()
    await submitButton.click()

    const tokenDisplay = page.getByTestId('token-value')
    await expect(tokenDisplay).toBeVisible({ timeout: 10_000 })

    const firstToken = (await tokenDisplay.inputValue()).trim()

    const closeButton = page.getByRole('button', { name: /^i have saved the token$|close|done|ok/i }).last()
    await closeButton.click()

    await page.goto('/app/settings/tokens', { waitUntil: 'domcontentloaded' })

    await expect(page.getByRole('cell', { name: 'display-once-token' })).toBeVisible()

    const tokensList = page.locator('table, [class*="token-list"], [class*="tokens-grid"]').first()
    const tokenText = await tokensList.textContent()
    expect(tokenText).not.toContain(firstToken)
    expect(tokenText).toContain('display-once-token')

    await api.dispose()
  })
})
