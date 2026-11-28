import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { buildUser } from '../../../test/fixtures'
import { resetLeafletMockState } from '../../../test/leafletMockState'
import { useAuthStore } from '../../auth/authStore'
import type { HomeResponse } from '../../../contracts/generated/home'
import type { DemoContentSeedStatusResponse } from '../../../contracts/generated/ops'
import { HomeSettingsPage } from '../HomeSettingsPage'

const homeFixture: HomeResponse = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'My Home',
  latitude: 52.2297,
  longitude: 21.0122,
  radiusMeters: 100,
  timeZoneId: 'Europe/Warsaw',
  createdAtUtc: '2026-01-01T00:00:00Z',
  locale: 'en-US',
  currency: 'EUR',
}

const RUN_ID = 'reseed-0123456789abcdef0123456789abcdef'
const ONBOARDING_RUN = 'onboarding-0123456789abcdef0123456789abcdef'

function serveLatest(...answers: DemoContentSeedStatusResponse[]) {
  const reads = { count: 0 }
  server.use(
    http.get('/api/home/demo-content/latest', () => {
      const answer = answers[Math.min(reads.count, answers.length - 1)]
      reads.count += 1
      return HttpResponse.json(answer)
    }),
  )
  return reads
}

beforeEach(() => {
  resetLeafletMockState()
  useAuthStore.setState({ status: 'authenticated', user: buildUser(['home.manage']) })
  vi.spyOn(apiClient.home, 'get').mockResolvedValue(homeFixture)
})

afterEach(() => {
  window.localStorage.clear()
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
  vi.restoreAllMocks()
})

function serveStart(answer: DemoContentSeedStatusResponse) {
  const starts = { count: 0 }
  server.use(
    http.post('/api/home/demo-content', () => {
      starts.count += 1
      return HttpResponse.json(answer)
    }),
  )
  return starts
}

const NONE: DemoContentSeedStatusResponse = { runId: null, state: 'none', deviceCount: 0 }

describe('HomeSettingsPage demo content', () => {
  it('follows the run it started until it reports the content ready', async () => {
    const starts = serveStart({ runId: RUN_ID, state: 'queued', deviceCount: 0 })
    const reads = serveLatest(
      NONE,
      { runId: RUN_ID, state: 'running', deviceCount: 0 },
      { runId: RUN_ID, state: 'succeeded', outcome: 'seeded', detail: 'Demo content is ready (4 devices).', deviceCount: 4 },
    )

    render(<HomeSettingsPage />)
    await waitFor(() => expect(reads.count).toBe(1))

    const user = setupUser()
    await user.click(await screen.findByTestId('seed-demo-content-button'))

    await waitFor(() => expect(starts.count).toBe(1))
    expect(await screen.findByTestId('demo-content-progress')).toBeInTheDocument()
    expect(screen.getByTestId('seed-demo-content-button')).toBeDisabled()

    await queryClient.invalidateQueries({ queryKey: queryKeys.demoContentLatest })
    await queryClient.invalidateQueries({ queryKey: queryKeys.demoContentLatest })
    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent(/Demo content ready/i)
    expect(screen.getByTestId('seed-demo-content-button')).toBeEnabled()
  })

  it('does not present a run that finished before the page opened as the current content', async () => {
    const reads = serveLatest({
      runId: RUN_ID,
      state: 'succeeded',
      outcome: 'seeded',
      detail: 'Demo content is ready (4 devices).',
      deviceCount: 4,
    })

    render(<HomeSettingsPage />)
    await waitFor(() => expect(reads.count).toBe(1))
    await settleQueries(queryClient)

    expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument()
    expect(screen.getByTestId('seed-demo-content-button')).toBeEnabled()
  })

  it('shows the backend reason and the workload settings link when the preflight refused the run', async () => {
    serveStart({ runId: RUN_ID, state: 'queued', deviceCount: 0 })
    serveLatest(NONE, {
      runId: RUN_ID,
      state: 'failed',
      outcome: 'preflightFailed',
      detail: "StorageClass '(cluster default)' not found on the cluster.",
      deviceCount: 0,
    })

    render(<HomeSettingsPage />)

    const user = setupUser()
    await user.click(await screen.findByTestId('seed-demo-content-button'))
    await screen.findByTestId('demo-content-progress')
    await queryClient.invalidateQueries({ queryKey: queryKeys.demoContentLatest })

    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent(/StorageClass '\(cluster default\)' not found/)
    expect(result).not.toHaveTextContent(/ready/i)
    expect(screen.getByRole('link', { name: /workload settings/i })).toHaveAttribute(
      'href',
      '/app/admin/integrations/workload-orchestrator',
    )
  })

  it('shows a refusal that started no run', async () => {
    serveStart({ runId: null, state: 'failed', outcome: 'noHome', detail: 'No home is configured yet.', deviceCount: 0 })

    render(<HomeSettingsPage />)

    const user = setupUser()
    await user.click(await screen.findByTestId('seed-demo-content-button'))

    expect(await screen.findByTestId('demo-content-result')).toHaveTextContent(/No home is configured yet/)
  })

  it('surfaces a request error', async () => {
    vi.spyOn(apiClient.home, 'seedDemoContent').mockRejectedValue(new Error('Boom: seeding failed'))

    render(<HomeSettingsPage />)

    const user = setupUser()
    await user.click(await screen.findByTestId('seed-demo-content-button'))

    expect(await screen.findByText(/Boom: seeding failed/)).toBeInTheDocument()
  })

  it('offers demo content when no virtual-devices plugin is installed', async () => {
    render(<HomeSettingsPage />)

    await screen.findByTestId('home-settings-save-button')
    expect(await screen.findByTestId('seed-demo-content-button')).toBeInTheDocument()
  })

  it('shows a run another admin started and keeps the start disabled while it runs', async () => {
    serveLatest({ runId: RUN_ID, state: 'running', deviceCount: 0 })

    render(<HomeSettingsPage />)

    expect(await screen.findByTestId('demo-content-progress')).toBeInTheDocument()
    expect(screen.getByTestId('seed-demo-content-button')).toBeDisabled()
  })

  it('shows the onboarding run while no later run exists', async () => {
    serveLatest({
      runId: ONBOARDING_RUN,
      state: 'failed',
      outcome: 'workloadNotHealthy',
      detail: 'The virtual-devices simulator workload did not become healthy within 180 s.',
      deviceCount: 0,
    })

    render(<HomeSettingsPage />)

    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent(/did not become healthy within 180 s/)
    expect(result).not.toHaveTextContent(/Home settings/)
    expect(screen.getByRole('link', { name: /workload settings/i })).toBeInTheDocument()
  })

  it('keeps the run it started when an earlier latest read answers after the start', async () => {
    serveStart({ runId: RUN_ID, state: 'queued', deviceCount: 0 })
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => {
      release = resolve
    })
    const answered = { stale: false }
    server.use(
      http.get('/api/home/demo-content/latest', async () => {
        await held
        answered.stale = true
        return HttpResponse.json(NONE)
      }),
    )

    render(<HomeSettingsPage />)
    const user = setupUser()
    await user.click(await screen.findByTestId('seed-demo-content-button'))
    expect(await screen.findByTestId('demo-content-progress')).toBeInTheDocument()

    release()
    await waitFor(() => expect(answered.stale).toBe(true))
    await settleQueries(queryClient)

    expect(screen.getByTestId('demo-content-progress')).toBeInTheDocument()
    expect(screen.getByTestId('seed-demo-content-button')).toBeDisabled()
  })
})
