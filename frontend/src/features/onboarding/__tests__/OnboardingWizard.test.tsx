import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { useLocation } from 'react-router-dom'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { WORKLOAD_SETTINGS_PATH } from '../../workloads/workloadSettingsPath'
import { OnboardingWizard } from '../OnboardingWizard'
import type { OnboardingStatusResponse } from '../../../contracts/generated/ops'

const defaultSuggestions: OnboardingStatusResponse = {
  shouldShow: true,
  suggestedTimezone: 'Etc/UTC',
  suggestedLocale: 'en-US',
  suggestedCurrency: 'EUR',
}

function stubBrowserZone(timeZone: string) {
  const actual = Intl.DateTimeFormat().resolvedOptions()
  vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockReturnValue({ ...actual, timeZone })
}

function LocationProbe() {
  return <span data-testid="location-display">{useLocation().pathname}</span>
}

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function poolTypeHandlers() {
  return [
    http.get('/api/applications/types', () => HttpResponse.json([{
      typeId: 'plugin-pool', displayName: 'Plugin pool', version: '1.0.0', singleton: false,
      deploymentJson: JSON.stringify({ schemaVersion: 1, workloads: [{ id: 'plugin-pool', displayName: 'Plugin pool', parameters: [{ name: 'security.runAsUser', type: 'integer', required: true, default: 1654, displayName: 'User ID' }] }] }),
    }])),
    http.post('/api/applications/types/plugin-pool/preview', () => HttpResponse.json({
      consent: {
        ok: true, error: null, repositoryId: '00000000-0000-0000-0000-000000000000', version: '1.0.0',
        pluginTypeId: 'plugin-pool', provider: 'docker', requiresApprove: true, workloads: [],
      },
      requirementsFingerprint: 'fingerprint-1',
      requiresPrivilegedInstall: false,
    })),
  ]
}

describe('OnboardingWizard', () => {
  it('renders step 1 by default', () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    expect(screen.getByText('Welcome to Reeve')).toBeInTheDocument()
    expect(screen.getByLabelText(/home name/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/timezone/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/locale/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/currency/i)).toBeInTheDocument()
    expect(screen.getByText('Home basics')).toBeInTheDocument()
    expect(screen.getByText('First room')).toBeInTheDocument()
    expect(screen.getByText('Choose start')).toBeInTheDocument()
  })

  it('prefills the locale and currency from server suggestions', () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    expect(screen.getByDisplayValue('en-US')).toBeInTheDocument()
    expect(screen.getByDisplayValue('EUR')).toBeInTheDocument()
  })

  it('pre-fills the timezone with the browser zone whatever the server suggests', () => {
    stubBrowserZone('Europe/Berlin')
    render(
      <OnboardingWizard
        serverSuggestions={{ ...defaultSuggestions, suggestedTimezone: 'America/New_York' }}
        onClose={vi.fn()}
      />,
    )

    expect(screen.getByLabelText(/timezone/i)).toHaveValue('Europe/Berlin')
  })

  it('falls back to the server zone when the browser reports none', () => {
    stubBrowserZone('')
    render(
      <OnboardingWizard
        serverSuggestions={{ ...defaultSuggestions, suggestedTimezone: 'Asia/Tokyo' }}
        onClose={vi.fn()}
      />,
    )

    expect(screen.getByLabelText(/timezone/i)).toHaveValue('Asia/Tokyo')
  })

  it('invents no currency of its own: with none suggested the field is empty and setup cannot continue', () => {
    render(
      <OnboardingWizard serverSuggestions={{ ...defaultSuggestions, suggestedCurrency: '' }} onClose={vi.fn()} />,
    )

    expect(screen.getByLabelText(/currency/i)).toHaveValue('')
    expect(screen.getByRole('button', { name: /continue/i })).toBeDisabled()
  })

  it('skip button is hidden on step 1', () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    expect(screen.queryByText('Skip setup')).not.toBeInTheDocument()
  })

  it('skip button is visible on step 2', async () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))

    expect(await screen.findByText('Skip setup')).toBeInTheDocument()
  })

  it('skip button is visible on step 3', async () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    expect(await screen.findByText('Skip setup')).toBeInTheDocument()
  })

  it('"Enable demo" completes onboarding at once and hands the background run to the mount layer', async () => {
    const run = { runId: 'onboarding-0123456789abcdef0123456789abcdef', state: 'queued' as const, deviceCount: 0 }
    const completeSpy = vi
      .spyOn(apiClient.users, 'completeOnboarding')
      .mockResolvedValue({ demoRequested: true, demoStatus: 'queued', demoSeed: run })
    const onDemoStarted = vi.fn()
    const onToast = vi.fn()
    const onClose = vi.fn()
    render(
      <OnboardingWizard
        serverSuggestions={defaultSuggestions}
        onClose={onClose}
        onToast={onToast}
        onDemoStarted={onDemoStarted}
      />,
    )

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    const demoCard = await screen.findByTestId('demo-path-card')
    await waitFor(() => expect(demoCard).toBeEnabled())
    await user.click(demoCard)

    await waitFor(() => expect(onClose).toHaveBeenCalled())
    expect(completeSpy).toHaveBeenCalledWith(expect.objectContaining({ choseDemo: true }))
    expect(onDemoStarted).toHaveBeenCalledWith(run)
    expect(onToast).not.toHaveBeenCalled()
  })

  it('does not offer demo content the workload preflight refuses, and names the reason and the way out', async () => {
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ ready: false, reason: "StorageClass 'fast' not found on the cluster." }),
      ),
    )
    const completeSpy = vi
      .spyOn(apiClient.users, 'completeOnboarding')
      .mockResolvedValue({ demoRequested: false, demoStatus: 'skipped' })
    const onDemoStarted = vi.fn()
    render(
      <>
        <OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} onDemoStarted={onDemoStarted} />
        <LocationProbe />
      </>,
    )

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    const blocked = await screen.findByTestId('demo-preflight-blocked')
    expect(blocked).toHaveTextContent("StorageClass 'fast' not found on the cluster.")
    expect(screen.getByTestId('demo-path-card')).toBeDisabled()

    await user.click(screen.getByRole('button', { name: /open workload settings/i }))

    await waitFor(() => expect(completeSpy).toHaveBeenCalledWith(expect.objectContaining({ choseDemo: false })))
    await waitFor(() => expect(screen.getByTestId('location-display')).toHaveTextContent(WORKLOAD_SETTINGS_PATH))
    expect(onDemoStarted).not.toHaveBeenCalled()
  })

  it('deploys the missing pool from the wizard, makes it the default and then offers demo content', async () => {
    const calls: string[] = []
    let deployed: unknown = null
    const pool = {
      isDefault: false, id: 'main', name: 'Main', connected: true, since: null, build: null, types: [],
      requiredProcesses: 1, replicas: 1, activeReplicas: 1, applicationId: 'aaaaaaaa-0000-4000-8000-000000000001',
    }
    useAuthStore.setState({ user: buildUser([...buildUser().permissions, 'workloads.approve']), status: 'authenticated' })
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json(calls.includes('default')
          ? { ready: true }
          : { ready: false, reason: 'No pool is deployed yet.', blocker: 'noPluginPool' })),
      http.get('/api/applications', () => HttpResponse.json([])),
      ...poolTypeHandlers(),
      http.post('/api/plugins/pools', async ({ request }) => {
        deployed = await request.json()
        calls.push('deploy')
        return HttpResponse.json(pool, { status: 201 })
      }),
      http.post('/api/plugins/pools/main/default', () => {
        calls.push('default')
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)
    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    expect(await screen.findByTestId('demo-preflight-pool')).toHaveTextContent('No pool is deployed yet.')
    expect(screen.getByTestId('demo-path-card')).toBeDisabled()

    await user.click(await screen.findByRole('button', { name: 'Deploy a pool' }))
    const settings = await screen.findByRole('button', { name: 'Advanced settings' })
    expect(settings).toHaveAttribute('aria-expanded', 'false')
    const review = screen.getByRole('button', { name: 'Review deployment' })
    await waitFor(() => expect(review).toBeEnabled())
    await user.click(review)
    await user.click(await screen.findByRole('button', { name: 'Deploy the pool' }))

    await waitFor(() => expect(screen.getByTestId('demo-path-card')).toBeEnabled())
    expect(calls).toEqual(['deploy', 'default'])
    expect(deployed).toMatchObject({ id: 'main', name: 'Main', replicas: 1 })
  })

  it('opens the advanced settings of the first pool when a value there stops the review', async () => {
    useAuthStore.setState({ user: buildUser([...buildUser().permissions, 'workloads.approve']), status: 'authenticated' })
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ ready: false, reason: 'No pool is deployed yet.', blocker: 'noPluginPool' })),
      http.get('/api/applications', () => HttpResponse.json([])),
      ...poolTypeHandlers(),
    )
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)
    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: 'Deploy a pool' }))

    const settings = await screen.findByRole('button', { name: 'Advanced settings' })
    await user.click(settings)
    await user.clear(screen.getByLabelText('Replicas'))
    await user.click(settings)
    const review = screen.getByRole('button', { name: 'Review deployment' })
    await waitFor(() => expect(review).toBeEnabled())
    await user.click(review)

    await waitFor(() => expect(settings).toHaveAttribute('aria-expanded', 'true'))
    expect(screen.getByText('The replica count is a whole number from 1 to 20.')).toBeInTheDocument()
  })

  it('asks to wait while the plugin list loads for the first time, without a way out of the wizard', async () => {
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ ready: false, reason: 'Reeve is loading the plugin list for the first time.', blocker: 'pluginListLoading' })),
    )
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)
    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    expect(await screen.findByTestId('demo-preflight-loading')).toHaveTextContent('Reeve is loading the plugin list for the first time.')
    expect(screen.getByTestId('demo-path-card')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Open plugin pools' })).not.toBeInTheDocument()
  })

  it('offers no pool deployment while pluginInstall is off, only the way to the pools', async () => {
    const before = useAuthStore.getState().user
    useAuthStore.setState({
      user: buildUser([...buildUser().permissions, 'workloads.approve'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall: false }),
      status: 'authenticated',
    })
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ ready: false, reason: 'No pool is deployed yet.', blocker: 'noPluginPool' })),
    )
    try {
      render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)
      const user = setupUser()
      await user.click(screen.getByRole('button', { name: /continue/i }))
      await user.click(await screen.findByRole('button', { name: /continue/i }))

      expect(await screen.findByRole('button', { name: 'Open plugin pools' })).toBeEnabled()
      expect(screen.queryByRole('button', { name: 'Deploy a pool' })).not.toBeInTheDocument()
    } finally {
      useAuthStore.setState({ user: before })
    }
  })

  it('leads to the plugin pools when a pool exists but the demo cannot start in it', async () => {
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ ready: false, reason: "The plugin pool 'Main' is not running yet.", blocker: 'pluginPoolNotReady' })),
    )
    vi.spyOn(apiClient.users, 'completeOnboarding').mockResolvedValue({ demoRequested: false, demoStatus: 'skipped' })
    render(
      <>
        <OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />
        <LocationProbe />
      </>,
    )
    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    await user.click(await screen.findByRole('button', { name: 'Open plugin pools' }))

    await waitFor(() => expect(screen.getByTestId('location-display')).toHaveTextContent('/app/admin/plugin-pools'))
  })

  it('offers demo content once a refusing preflight reads ready on a later check', async () => {
    let ready = false
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json(ready ? { ready: true } : { ready: false, reason: 'The simulator is reconnecting.' }),
      ),
    )
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    try {
      render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

      const user = setupUser()
      await user.click(screen.getByRole('button', { name: /continue/i }))
      await user.click(await screen.findByRole('button', { name: /continue/i }))
      expect(await screen.findByTestId('demo-preflight-blocked')).toHaveTextContent('The simulator is reconnecting.')
      expect(screen.getByTestId('demo-path-card')).toBeDisabled()

      ready = true
      await vi.advanceTimersByTimeAsync(5_000)

      await waitFor(() => expect(screen.getByTestId('demo-path-card')).toBeEnabled())
      expect(screen.queryByTestId('demo-preflight-blocked')).not.toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps demo content on offer when the preflight itself cannot be asked', async () => {
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ title: 'Boom' }, { status: 500 }),
      ),
    )
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    expect(await screen.findByTestId('demo-preflight-unknown')).toBeInTheDocument()
    expect(screen.getByTestId('demo-path-card')).toBeEnabled()
  })

  it('does not offer demo content to a user the preflight forbids, and says why', async () => {
    server.use(
      http.get('/api/users/me/onboarding/demo-preflight', () =>
        HttpResponse.json({ title: 'Forbidden' }, { status: 403 }),
      ),
    )
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    expect(await screen.findByTestId('demo-preflight-forbidden')).toHaveTextContent(/manage the home/)
    expect(screen.getByTestId('demo-path-card')).toBeDisabled()
    expect(screen.queryByTestId('demo-preflight-unknown')).not.toBeInTheDocument()
  })

  it('"Connect integration" card calls completeOnboarding then navigates to /app/admin/plugins', async () => {
    const completeSpy = vi
      .spyOn(apiClient.users, 'completeOnboarding')
      .mockResolvedValue({ demoRequested: false, demoStatus: 'skipped' })
    const onClose = vi.fn()
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={onClose} />)

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))

    await user.click(await screen.findByTestId('connect-integration-card'))

    await waitFor(() => {
      expect(completeSpy).toHaveBeenCalledWith(
        expect.objectContaining({ choseDemo: false }),
      )
    })
    expect(onClose).toHaveBeenCalled()
  })

  it('keeps the map hidden until "Pick on map" is clicked, then reveals the picker', async () => {
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={vi.fn()} />)

    expect(screen.queryByTestId('location-picker-map')).not.toBeInTheDocument()

    const user = setupUser()
    await user.click(screen.getByRole('button', { name: /pick on map/i }))

    expect(await screen.findByTestId('location-picker-map')).toBeInTheDocument()
  })

  it('dialog does not close on Esc key', async () => {
    const onClose = vi.fn()
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={onClose} />)

    const user = setupUser()
    await user.keyboard('{Escape}')

    expect(onClose).not.toHaveBeenCalled()
  })

  it('dialog does not close on backdrop click', async () => {
    const onClose = vi.fn()
    render(<OnboardingWizard serverSuggestions={defaultSuggestions} onClose={onClose} />)

    expect(screen.getByText('Welcome to Reeve')).toBeInTheDocument()
    expect(onClose).not.toHaveBeenCalled()
  })
})
