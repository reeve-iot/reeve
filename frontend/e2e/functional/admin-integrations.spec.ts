import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface OidcProvider {
  id?: string
  name: string
  issuer: string
  authorizationEndpoint: string
  tokenEndpoint: string
  clientId: string
  scope: string
  callbackPath: string
  autoProvisionUsers: boolean
  hasClientSecret: boolean
  useIdpRoles: boolean
  rolesClaimName: string | null
}

interface IntegrationsResponse {
  oidc: {
    enabled: boolean
    disableLocalLogin: boolean
    providers: OidcProvider[]
  }
  statuses: Array<{ kind: string; healthStatus: string; message: string | null }>
}

test.describe('Admin · Integrations · OIDC federation', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin integrations e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('admin adds a new OIDC provider through the UI and the settings round-trip is persisted', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-int-add`
    const providerName = `Authentik ${suffix}`
    const issuer = `https://auth.example.com/realms/${suffix}`
    const authEndpoint = `${issuer}/protocol/openid-connect/auth`
    const tokenEndpoint = `${issuer}/protocol/openid-connect/token`
    const clientId = `e2e-client-${suffix}`

    try {
      const initial = await json<IntegrationsResponse>(
        await api.get('/api/integrations'),
        'fetch initial integrations',
      )
      expect(initial.oidc.providers).toHaveLength(0)

      await loginThroughUi(page)
      await page.goto('/app/admin/integrations')

      await expect(page.getByRole('heading', { name: /OpenID Connect single sign-on/i })).toBeVisible()

      await page.getByRole('checkbox', { name: 'Enable OIDC sign-in' }).check()

      await page.getByRole('button', { name: 'Add provider' }).click()

      const providerBlock = page
        .locator('.MuiPaper-root')
        .filter({ has: page.getByRole('textbox', { name: 'Issuer' }) })
        .first()
      await expect(providerBlock).toBeVisible()
      await providerBlock.getByLabel('Name').fill(providerName)
      await providerBlock.getByRole('textbox', { name: 'Issuer' }).fill(issuer)
      await providerBlock.getByLabel('Authorization endpoint').fill(authEndpoint)
      await providerBlock.getByLabel('Token endpoint').fill(tokenEndpoint)
      await providerBlock.getByLabel('Client ID').fill(clientId)
      await providerBlock.getByLabel('Client secret').fill(`secret-${suffix}`)

      await page.getByRole('button', { name: /Save OIDC settings/i }).click()

      await expect.poll(
        async () => {
          const fresh = await json<IntegrationsResponse>(
            await api.get('/api/integrations'),
            'refetch integrations after save',
          )
          const found = fresh.oidc.providers.find((p) => p.name === providerName)
          if (!found) return null
          return {
            enabled: fresh.oidc.enabled,
            issuer: found.issuer,
            tokenEndpoint: found.tokenEndpoint,
            clientId: found.clientId,
            hasClientSecret: found.hasClientSecret,
          }
        },
        { timeout: 10_000 },
      ).toEqual({
        enabled: true,
        issuer,
        tokenEndpoint,
        clientId,
        hasClientSecret: true,
      })
    } finally {
      await api.dispose()
    }
  })

  test('save button label reflects the current provider count for at-a-glance feedback', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-int-count`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/integrations')

      await expect(page.getByRole('button', { name: /^Save OIDC settings$/i })).toBeVisible()

      await page.getByRole('button', { name: 'Add provider' }).click()
      await expect(page.getByRole('button', { name: /Save OIDC settings \(1 provider\)/i })).toBeVisible()

      await page.getByRole('button', { name: 'Add provider' }).click()
      await expect(page.getByRole('button', { name: /Save OIDC settings \(2 providers\)/i })).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('"Disable standard login" is gated on OIDC being enabled', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-int-gate`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/integrations')

      const oidcCheckbox = page.getByRole('checkbox', { name: 'Enable OIDC sign-in' })
      const disableLocalCheckbox = page.getByRole('checkbox', { name: /Disable standard login/i })

      await expect(oidcCheckbox).not.toBeChecked()
      await expect(disableLocalCheckbox).toBeDisabled()
      await expect(page.getByText(/OIDC must be enabled first/i)).toBeVisible()

      await oidcCheckbox.check()
      await expect(disableLocalCheckbox).toBeEnabled()

      void suffix
    } finally {
      await api.dispose()
    }
  })
})
