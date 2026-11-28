import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { featureKeys } from '../../../../contracts/featureKeys'
import { queryClient } from '../../../../lib/queryClient'
import { buildUser, integrationsFixture } from '../../../../test/fixtures'
import { render } from '../../../../test/render'
import { server } from '../../../../test/server'
import { setupUser } from '../../../../test/userEvent'
import { useAuthStore } from '../../../auth/authStore'
import { OidcIntegrationPage } from '../OidcIntegrationPage'

function renderPage(managedFeatures: string[]) {
  useAuthStore.setState({
    user: buildUser(['integrations.manage'], ['Administrator'], { managedFeatures }),
    status: 'authenticated',
  })
  return render(<OidcIntegrationPage />)
}

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
})

describe('OidcIntegrationPage managed by the deployment', () => {
  it('shows the declared providers read-only, with the notice and no write controls', async () => {
    renderPage([featureKeys.oidc])
    const user = setupUser()

    const name = await screen.findByDisplayValue('Authentik')
    expect(name).toHaveAttribute('readonly')
    await user.type(name, 'X')
    expect(name).toHaveValue('Authentik')
    const enable = screen.getByRole('checkbox', { name: /enable oidc sign-in/i })
    expect(enable).toBeDisabled()
    expect(enable).toBeChecked()
    expect(screen.getByLabelText(/client id/i)).toHaveAttribute('readonly')
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add provider/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /save oidc settings/i })).not.toBeInTheDocument()
  })

  it('is editable and shows no notice when the settings are kept in the database', async () => {
    renderPage([])

    const name = await screen.findByDisplayValue('Authentik')
    expect(name).not.toHaveAttribute('readonly')
    await setupUser().type(name, 'X')
    expect(name).toHaveValue('AuthentikX')
    expect(screen.getByRole('checkbox', { name: /enable oidc sign-in/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /add provider/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /save oidc settings/i })).toBeInTheDocument()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })

  it('shows the declared switch on with the reason it is held back while no administrator has a linked identity', async () => {
    const fixture = structuredClone(integrationsFixture)
    fixture.oidc.disableLocalLogin = true
    fixture.oidc.administratorHasLinkedIdentity = false
    server.use(http.get('/api/integrations', () => HttpResponse.json(fixture)))
    renderPage([featureKeys.oidc])

    expect(await screen.findByText(/standard login can only be disabled when at least one administrator has a linked oidc identity/i)).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: /disable standard login/i })).toBeChecked()
  })

  it('does not ask to add a provider when the deployment declares none', async () => {
    const fixture = structuredClone(integrationsFixture)
    fixture.oidc.enabled = false
    fixture.oidc.providers = []
    server.use(http.get('/api/integrations', () => HttpResponse.json(fixture)))
    renderPage([featureKeys.oidc])

    expect(await screen.findByText(/deployment configuration declares no sign-in providers/i)).toBeInTheDocument()
    expect(screen.queryByText(/add a provider/i)).not.toBeInTheDocument()
  })
})
