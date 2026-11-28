import { screen } from '@testing-library/react'
import { findEnabled, setupUser } from '../../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../../../test/render'
import { buildUser, integrationsFixture } from '../../../../test/fixtures'
import { server } from '../../../../test/server'
import { useAuthStore } from '../../../auth/authStore'
import { OidcIntegrationPage } from '../OidcIntegrationPage'

function renderPage() {
  useAuthStore.setState({
    user: buildUser(['integrations.manage']),
    status: 'authenticated',
  })
  return render(<OidcIntegrationPage />)
}

describe('OidcIntegrationPage', () => {
  it('renders the configured provider from the server', async () => {
    renderPage()

    expect(await screen.findByDisplayValue('Authentik')).toBeInTheDocument()
  })

  it('shows a provider nothing has contacted as configured, not checked, and never as healthy', async () => {
    renderPage()

    expect(await screen.findByText('Configured (not checked)')).toBeInTheDocument()
    expect(screen.queryByText('Healthy')).not.toBeInTheDocument()
    expect(screen.queryByText('ConfiguredNotChecked')).not.toBeInTheDocument()
  })

  it('disables the client secret field when deployment owns it', async () => {
    const fixture = structuredClone(integrationsFixture)
    fixture.oidc.providers[0]!.clientSecretManagedByDeployment = true
    server.use(http.get('/api/integrations', () => HttpResponse.json(fixture)))

    renderPage()

    const secret = await screen.findByLabelText(/client secret/i)
    expect(secret).toBeDisabled()
    expect(screen.getByText(/managed by deployment/i)).toBeInTheDocument()
  })

  it('offers the skip-two-factor opt-in for each provider, unchecked by default', async () => {
    renderPage()

    const skip = await screen.findByRole('checkbox', { name: /skip reeve's own two-factor prompt/i })
    expect(skip).not.toBeChecked()
  })

  it('shows no combination warning when skip-two-factor and trust-email are both selected', async () => {
    const user = setupUser()
    renderPage()

    await user.click(await screen.findByRole('checkbox', { name: /skip reeve's own two-factor prompt/i }))
    await user.click(screen.getByRole('checkbox', { name: /trust this provider's email claim/i }))

    expect(screen.queryByText(/account-takeover/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  describe('the notice about disabling standard login', () => {
    const NOTICE = /standard login can only be disabled when at least one administrator has a linked oidc identity/i

    function serveOidc(administratorHasLinkedIdentity: boolean, disableLocalLogin = false) {
      const fixture = structuredClone(integrationsFixture)
      fixture.oidc.administratorHasLinkedIdentity = administratorHasLinkedIdentity
      fixture.oidc.disableLocalLogin = disableLocalLogin
      server.use(http.get('/api/integrations', () => HttpResponse.json(fixture)))
    }

    it('stays hidden when an administrator has a linked identity, even with the option ticked', async () => {
      const user = setupUser()
      serveOidc(true)
      renderPage()

      await user.click(await findEnabled(() => screen.getByRole('checkbox', { name: /disable standard login/i })))

      expect(screen.getByRole('checkbox', { name: /disable standard login/i })).toBeChecked()
      expect(screen.queryByText(NOTICE)).not.toBeInTheDocument()
    })

    it('appears once the option is ticked while no administrator has a linked identity', async () => {
      const user = setupUser()
      serveOidc(false)
      renderPage()

      const option = await findEnabled(() => screen.getByRole('checkbox', { name: /disable standard login/i }))
      expect(screen.queryByText(NOTICE)).not.toBeInTheDocument()

      await user.click(option)
      expect(await screen.findByText(NOTICE)).toBeInTheDocument()

      await user.click(option)
      expect(screen.queryByText(NOTICE)).not.toBeInTheDocument()
    })
  })

  describe('the save button', () => {
    it('is disabled until the form differs from the saved settings', async () => {
      const user = setupUser()
      renderPage()

      const name = await screen.findByLabelText(/^name$/i)
      const save = screen.getByRole('button', { name: /save oidc settings/i })
      expect(save).toBeDisabled()

      await user.type(name, 'x')
      expect(save).toBeEnabled()

      await user.type(name, '{Backspace}')
      expect(save).toBeDisabled()
    })

    it('confirms a successful save and goes back to disabled against the new baseline', async () => {
      const user = setupUser()
      renderPage()

      await user.type(await screen.findByLabelText(/^name$/i), ' SSO')
      await user.click(screen.getByRole('button', { name: /save oidc settings/i }))

      expect(await screen.findByText(/oidc settings saved/i)).toBeInTheDocument()
      expect(await screen.findByDisplayValue('Authentik SSO')).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /save oidc settings/i })).toBeDisabled()
    })

    it('shows no confirmation when the save is refused, and stays enabled', async () => {
      const user = setupUser()
      server.use(
        http.put('/api/integrations/oidc', () =>
          HttpResponse.json({ message: 'Refused.' }, { status: 400 }),
        ),
      )
      renderPage()

      await user.type(await screen.findByLabelText(/^name$/i), ' SSO')
      await user.click(screen.getByRole('button', { name: /save oidc settings/i }))

      await vi.waitFor(() =>
        expect(screen.getByRole('button', { name: /save oidc settings/i })).toBeEnabled(),
      )
      expect(screen.queryByText(/oidc settings saved/i)).not.toBeInTheDocument()
    })
  })

  it('sends skipTwoFactor in the save payload', async () => {
    const user = setupUser()
    let sentSkipTwoFactor: boolean | undefined
    server.use(
      http.put('/api/integrations/oidc', async ({ request }) => {
        const body = (await request.json()) as { providers: Array<{ skipTwoFactor?: boolean }> }
        sentSkipTwoFactor = body.providers[0]?.skipTwoFactor
        return HttpResponse.json({ enabled: true, disableLocalLogin: false, providers: [] })
      }),
    )

    renderPage()

    await user.click(await screen.findByRole('checkbox', { name: /skip reeve's own two-factor prompt/i }))
    await user.click(screen.getByRole('button', { name: /save oidc settings/i }))

    await vi.waitFor(() => expect(sentSkipTwoFactor).toBe(true))
  })

  describe('a prompt pinned in the authorization endpoint', () => {
    const WARNING = /sign-ins from the mobile app can then complete silently/i

    it('warns as the endpoint is typed, before anything is saved', async () => {
      const user = setupUser()
      renderPage()

      const endpoint = await screen.findByLabelText(/authorization endpoint/i)
      expect(screen.queryByText(WARNING)).not.toBeInTheDocument()

      await user.clear(endpoint)
      await user.type(endpoint, 'https://auth.example.com/application/o/authorize/?prompt=consent')

      expect(await screen.findByText(WARNING)).toBeInTheDocument()
    })

    it('retires the warning when the parameter is taken back out', async () => {
      const user = setupUser()
      renderPage()

      const endpoint = await screen.findByLabelText(/authorization endpoint/i)
      await user.clear(endpoint)
      await user.type(endpoint, 'https://auth.example.com/application/o/authorize/?prompt=none')
      expect(await screen.findByText(WARNING)).toBeInTheDocument()

      await user.clear(endpoint)
      await user.type(endpoint, 'https://auth.example.com/application/o/authorize/')
      expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
    })

    it('does not fire for an endpoint that merely carries other parameters', async () => {
      const user = setupUser()
      renderPage()

      const endpoint = await screen.findByLabelText(/authorization endpoint/i)
      await user.clear(endpoint)
      await user.type(endpoint, 'https://auth.example.com/authorize?acr_values=prompt-ish&kc_idp_hint=corp')

      expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
    })

    it('does not claim a prompt blocks re-authentication, because it no longer does', async () => {
      const user = setupUser()
      renderPage()

      const endpoint = await screen.findByLabelText(/authorization endpoint/i)
      await user.clear(endpoint)
      await user.type(endpoint, 'https://auth.example.com/authorize?prompt=consent')

      const warning = await screen.findByText(WARNING)
      expect(warning).toHaveTextContent(/re-authentication inside reeve is unaffected/i)
      expect(warning).not.toHaveTextContent(/locks|cannot enrol|cannot enroll|password-less accounts/i)
    })
  })
})
