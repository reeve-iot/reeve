import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { buildUser } from '../../../test/fixtures'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { answerStepUpCeremony, TEST_STEP_UP_TOKEN } from '../../../test/stepUp'
import type { StoredSecretInventoryItem } from '../../../contracts/secretProviderContracts'
import { useAuthStore } from '../../auth/authStore'
import { clearProviderRoundTrip, rememberProviderProof } from '../../auth/stepUpProviderRoundTrip'
import { StoredSecretsPage } from './StoredSecretsPage'

const pluginItem = {
  location: { kind: 'plugin' as const, instanceId: '11111111-1111-4111-8111-111111111111', fieldName: 'apiToken' },
  instanceName: 'Kitchen bridge', ownerName: 'Acme connector', pluginTypeId: 'acme.connector',
  status: 'stored_value' as const,
}
const workloadItem = {
  location: { kind: 'workload' as const, workloadId: '22222222-2222-4222-8222-222222222222', groupName: 'auth', parameterName: 'token' },
  instanceName: 'Metrics collector', ownerName: 'Telemetry', workloadId: 'metrics-collector',
  status: 'stored_value' as const,
}
const providers = {
  providers: [{ id: 'vault', type: 'vault', allowedPrefixes: ['home/'], supportsListing: false, supportsVersions: false }],
  requireReferences: false,
}

function list(items: StoredSecretInventoryItem[] = [pluginItem]) {
  server.use(
    http.get('/api/secrets/stored-values', () => HttpResponse.json(items)),
    http.get('/api/secrets/providers', () => HttpResponse.json(providers)),
    http.get('/api/secrets/policy', () => HttpResponse.json({ requireReferences: false })),
  )
}

describe('StoredSecretsPage', () => {
  afterEach(() => vi.useRealTimers())
  beforeEach(() => {
    clearProviderRoundTrip()
    useAuthStore.setState({ user: buildUser(['secrets.bind']), status: 'authenticated' })
  })

  it('lists owner and location names without exposing values', async () => {
    list([pluginItem, workloadItem])
    render(<StoredSecretsPage />)

    expect(await screen.findByText(/Kitchen bridge/)).toBeInTheDocument()
    expect(screen.getByText('acme.connector')).toBeInTheDocument()
    expect(screen.getByText('Plugin instance · Kitchen bridge')).toBeInTheDocument()
    expect(screen.getByText('apiToken')).toBeInTheDocument()
    expect(screen.getByText('metrics-collector')).toBeInTheDocument()
    expect(screen.getByText('Workload instance · Metrics collector')).toBeInTheDocument()
    expect(screen.getByText('auth / token')).toBeInTheDocument()
    expect(screen.queryByText(/super-secret|stored-secret-value/i)).not.toBeInTheDocument()
  })

  it('keeps the inventory and the move control while the reveal is switched off', async () => {
    useAuthStore.setState({
      user: buildUser(['secrets.bind'], ['Administrator'], { matterBridge: true, managedFeatures: [], secretReveal: false }),
      status: 'authenticated',
    })
    list()
    render(<StoredSecretsPage />)

    expect(await screen.findByText(/Kitchen bridge/)).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reveal once' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Move to provider' })).toBeEnabled()
  })

  it('offers a one-click reveal after a matching provider return and spends its proof once', async () => {
    const user = setupUser()
    list()
    let revealCount = 0
    server.use(http.post('/api/secrets/stored-values/reveal', async ({ request }) => {
      revealCount += 1
      expect(await request.json()).toEqual({ location: pluginItem.location, stepUpToken: 'provider-proof' })
      return HttpResponse.json({ value: 'revealed-once' })
    }))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'provider-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`, resumeContext: pluginItem.location,
    })

    render(<StoredSecretsPage />)

    await user.click(await screen.findByRole('button', { name: /reveal now/i }))
    expect(await screen.findByDisplayValue('revealed-once')).toBeInTheDocument()
    expect(revealCount).toBe(1)
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
    await user.click(screen.getByRole('button', { name: /dismiss/i }))
    await waitFor(() => expect(screen.getByRole('button', { name: /reveal now/i })).toBeDisabled())
  })

  it('matches the returned location by its fields even when key order differs', async () => {
    list()
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'provider-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`,
      resumeContext: { fieldName: 'apiToken', kind: 'plugin', instanceId: pluginItem.location.instanceId },
    })

    render(<StoredSecretsPage />)

    expect(await screen.findByText(/Identity confirmed\. Reveal apiToken \(Plugin instance · Kitchen bridge\) once when ready\./)).toBeInTheDocument()
  })

  it('keeps the unreadable-value error on the resumed reveal path', async () => {
    const user = setupUser()
    list()
    server.use(http.post('/api/secrets/stored-values/reveal', () =>
      HttpResponse.json({ outcome: 'unreadable' }, { status: 409 }),
    ))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'provider-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`, resumeContext: pluginItem.location,
    })

    render(<StoredSecretsPage />)
    await user.click(await screen.findByRole('button', { name: /reveal now/i }))

    expect(await screen.findByText('This stored value cannot be decrypted and was not revealed.')).toBeInTheDocument()
  })

  it('visibly discards a provider proof for a different purpose', async () => {
    list()
    rememberProviderProof({
      purpose: 'disable_2fa', token: 'wrong-purpose', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`,
    })
    render(<StoredSecretsPage />)
    expect(await screen.findByText(/did not match this reveal and was discarded/i)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('visibly refuses an expired provider proof', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    list()
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'expired', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`, resumeContext: pluginItem.location,
    })
    vi.setSystemTime(new Date('2026-10-07T12:05:00Z'))
    render(<StoredSecretsPage />)
    expect(await screen.findByText(/confirmation expired/i)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('requires step-up for reveal, then clears the value on dismiss without fetching it again', async () => {
    const user = setupUser()
    list()
    let inventoryReads = 0
    let revealReads = 0
    let receivedToken = ''
    server.use(
      http.get('/api/secrets/stored-values', () => { inventoryReads += 1; return HttpResponse.json([pluginItem]) }),
      http.post('/api/users/me/step-up/begin', () => HttpResponse.json({ challengeToken: 'challenge', availableMethods: ['totp'] })),
      http.post('/api/users/me/step-up/verify', () => HttpResponse.json({ stepUpToken: TEST_STEP_UP_TOKEN, expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/secrets/stored-values/reveal', async ({ request }) => {
        revealReads += 1
        receivedToken = ((await request.json()) as { stepUpToken: string }).stepUpToken
        return HttpResponse.json({ value: 'super-secret-value' })
      }),
    )
    render(<StoredSecretsPage />)

    await user.click(await screen.findByRole('button', { name: 'Reveal once' }))
    expect(await screen.findByText(/fresh sign-in check/i)).toBeInTheDocument()
    expect(screen.queryByLabelText('Stored value')).not.toBeInTheDocument()
    await answerStepUpCeremony(user)
    expect(await screen.findByDisplayValue('super-secret-value')).toBeInTheDocument()
    expect(receivedToken).toBe(TEST_STEP_UP_TOKEN)

    await user.click(screen.getByRole('button', { name: 'Dismiss' }))
    await waitFor(() => expect(screen.queryByDisplayValue('super-secret-value')).not.toBeInTheDocument())
    expect(inventoryReads).toBe(1)
    expect(revealReads).toBe(1)
  })

  it.each([
    ['match', 'The value matched and the reference was bound.'],
    ['mismatch', 'The provider value does not match the stored value. Nothing changed.'],
    ['unresolved', 'The provider reference could not be resolved. Nothing changed.'],
    ['policyRefused', 'This field or provider reference is not allowed for secret binding. Nothing changed.'],
    ['unreadable', 'This stored value cannot be decrypted. Nothing changed.'],
    ['concurrentChange', 'The stored value changed during this operation. Nothing changed.'],
    ['activeUpdate', 'A workload update is in progress. Try again when it finishes.'],
    ['validationRefused', 'The workload cannot accept this reference in its current state. Nothing changed.'],
    ['hostRefused', 'The host could not validate this workload. Nothing changed.'],
  ])('reports the %s bind outcome', async (outcome, message) => {
    const user = setupUser()
    const item = outcome === 'match' ? workloadItem : pluginItem
    list([item])
    let receivedBody: unknown
    server.use(
      http.post('/api/secrets/stored-values/bind', async ({ request }) => {
        receivedBody = await request.json()
        return HttpResponse.json({ outcome })
      }),
    )
    render(<StoredSecretsPage />)

    const moveButton = await screen.findByRole('button', { name: 'Move to provider' })
    if (item === workloadItem) {
      expect(moveButton).toBeEnabled()
    }
    await user.click(moveButton)
    await user.click(await screen.findByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /vault/ }))
    await user.type(screen.getByLabelText('Path'), 'home/plugin')
    await user.type(screen.getByLabelText('Key'), 'token')
    await user.click(screen.getByRole('button', { name: 'Check and move' }))
    expect(await screen.findByText((text) => text.includes(message))).toBeInTheDocument()
    expect(receivedBody).toEqual({
      location: item.location,
      reference: 'ref:vault:home/plugin#token',
    })
  })

  it.each([
    ['unreadable', 'This stored value cannot be decrypted. Nothing changed.'],
    ['concurrentChange', 'The stored value changed during this operation. Nothing changed.'],
  ])('reports a %s bind conflict with its specific message', async (outcome, message) => {
    const user = setupUser()
    list([pluginItem])
    server.use(http.post('/api/secrets/stored-values/bind', () => HttpResponse.json({ outcome }, { status: 409 })))
    render(<StoredSecretsPage />)

    await user.click(await screen.findByRole('button', { name: 'Move to provider' }))
    await user.click(await screen.findByRole('combobox'))
    await user.click(await screen.findByRole('option', { name: /vault/ }))
    await user.type(screen.getByLabelText('Path'), 'home/plugin')
    await user.type(screen.getByLabelText('Key'), 'token')
    await user.click(screen.getByRole('button', { name: 'Check and move' }))
    expect(await screen.findByText((text) => text.includes(message))).toBeInTheDocument()
  })

  it('keeps the session when reveal refuses an expired step-up proof', async () => {
    const user = setupUser()
    list()
    server.use(
      http.post('/api/users/me/step-up/begin', () => HttpResponse.json({ challengeToken: 'challenge', availableMethods: ['totp'] })),
      http.post('/api/users/me/step-up/verify', () => HttpResponse.json({ stepUpToken: TEST_STEP_UP_TOKEN, expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/secrets/stored-values/reveal', () => HttpResponse.json(
        { title: 'Forbidden', detail: 'step_up_required', status: 403 }, { status: 403 },
      )),
    )
    render(<StoredSecretsPage />)

    await user.click(await screen.findByRole('button', { name: 'Reveal once' }))
    await answerStepUpCeremony(user)
    expect(await screen.findByText('The secret could not be revealed. Try again.')).toBeInTheDocument()
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('distinguishes an unreadable stored value from a refused reveal', async () => {
    const user = setupUser()
    list()
    server.use(
      http.post('/api/users/me/step-up/begin', () => HttpResponse.json({ challengeToken: 'challenge', availableMethods: ['totp'] })),
      http.post('/api/users/me/step-up/verify', () => HttpResponse.json({ stepUpToken: TEST_STEP_UP_TOKEN, expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/secrets/stored-values/reveal', () => HttpResponse.json(
        { outcome: 'unreadable' }, { status: 409 },
      )),
    )
    render(<StoredSecretsPage />)

    await user.click(await screen.findByRole('button', { name: 'Reveal once' }))
    await answerStepUpCeremony(user)
    expect(await screen.findByText('This stored value cannot be decrypted and was not revealed.')).toBeInTheDocument()
  })
})
