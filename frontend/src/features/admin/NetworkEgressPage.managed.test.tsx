import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { setupUser } from '../../test/userEvent'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { featureKeys } from '../../contracts/featureKeys'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { NetworkEgressPage } from './NetworkEgressPage'

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['egress.view', 'egress.manage'], ['Administrator'], { matterBridge: true, managedFeatures }),
  })
}

describe('NetworkEgressPage — managed by the deployment', () => {
  it('shows the notice and the list but offers no way to change the allowlist', async () => {
    signIn([featureKeys.egress])
    render(<NetworkEgressPage />)

    expect(await screen.findByText('api.weather.example')).toBeInTheDocument()
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add entries/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^delete /i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /edit note/i })).not.toBeInTheDocument()
    for (const toggle of screen.getAllByRole('switch')) {
      expect(toggle).toBeDisabled()
    }
  })

  it('disables Unblock on the blocked list while the allowlist is managed', async () => {
    const user = setupUser()
    signIn([featureKeys.egress])
    render(<NetworkEgressPage />)

    await user.click(await screen.findByRole('tab', { name: /blocked/i }))

    const unblock = await screen.findAllByRole('button', { name: /^unblock /i })
    for (const button of unblock) {
      expect(button).toBeDisabled()
    }
  })

  it('fetches the allowlist once when the page is managed from the start', async () => {
    signIn([featureKeys.egress])
    let listCalls = 0
    server.use(
      http.get('/api/admin/egress/allowlist', () => {
        listCalls += 1
        return HttpResponse.json([])
      }),
    )
    render(<NetworkEgressPage />)

    expect(await screen.findByText('No allowlist entries.')).toBeInTheDocument()
    expect(listCalls).toBe(1)
  })

  it('stays editable and shows no notice when the feature is not managed', async () => {
    signIn([])
    render(<NetworkEgressPage />)

    expect(await screen.findByRole('button', { name: /add entries/i })).toBeEnabled()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })

  it('turns read-only on the first refused write, closes the open dialog and reloads the list', async () => {
    const user = setupUser()
    signIn([])
    let listCalls = 0
    server.use(
      http.get('/api/admin/egress/allowlist', () => {
        listCalls += 1
        return HttpResponse.json([])
      }),
      http.post('/api/admin/egress/allowlist', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.egress },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', () =>
        HttpResponse.json(
          buildUser(['egress.view', 'egress.manage'], ['Administrator'], {
            matterBridge: true,
            managedFeatures: [featureKeys.egress],
          }),
        ),
      ),
    )
    render(<NetworkEgressPage />)

    await user.click(await screen.findByRole('button', { name: /add entries/i }))
    const dialog = await screen.findByRole('dialog')
    await user.type(within(dialog).getByLabelText(/patterns/i), 'api.new.example')
    const callsBefore = listCalls
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    const region = await screen.findByRole('status')
    expect(within(region).getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add entries/i })).not.toBeInTheDocument()
    await waitFor(() => expect(listCalls).toBeGreaterThan(callsBefore))
  }, 15000)
})
