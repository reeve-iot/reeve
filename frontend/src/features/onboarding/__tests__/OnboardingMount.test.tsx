import { useState } from 'react'
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react'
import Drawer from '@mui/material/Drawer'
import { setupUser } from '../../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import type { DemoContentSeedStatusResponse } from '../../../contracts/generated/ops'
import { OnboardingMount } from '../OnboardingMount'

const ONBOARDING_RUN = 'onboarding-0123456789abcdef0123456789abcdef'
const RESEED_RUN = 'reseed-fedcba9876543210fedcba9876543210'
const LATEST_URL = '/api/home/demo-content/latest'

const onboardingFailure: DemoContentSeedStatusResponse = {
  runId: ONBOARDING_RUN,
  state: 'failed',
  outcome: 'preflightFailed',
  detail: "StorageClass '(cluster default)' not found on the cluster.",
  deviceCount: 0,
}

function serveLatest(...answers: DemoContentSeedStatusResponse[]) {
  const reads = { count: 0 }
  server.use(
    http.get(LATEST_URL, () => {
      const answer = answers[Math.min(reads.count, answers.length - 1)]
      reads.count += 1
      return HttpResponse.json(answer)
    }),
  )
  return reads
}

function ClosableDrawer() {
  const [open, setOpen] = useState(true)
  return (
    <Drawer open={open} anchor="right">
      <button type="button" onClick={() => setOpen(false)}>
        Close drawer
      </button>
    </Drawer>
  )
}

beforeEach(() => {
  useAuthStore.setState({ status: 'authenticated', user: buildUser(['home.manage']) })
  vi.spyOn(apiClient.users, 'getOnboardingStatus').mockResolvedValue({
    shouldShow: false,
    suggestedTimezone: 'Etc/UTC',
    suggestedLocale: 'en-US',
    suggestedCurrency: 'EUR',
  })
})

afterEach(() => {
  window.localStorage.clear()
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
  vi.restoreAllMocks()
})

describe('OnboardingMount demo run', () => {
  it('shows a running demo run and then its failure with the backend reason', async () => {
    const reads = serveLatest(
      { runId: ONBOARDING_RUN, state: 'running', deviceCount: 0 },
      {
        runId: ONBOARDING_RUN,
        state: 'failed',
        outcome: 'simulatorUnavailable',
        detail: 'The virtual-devices simulator did not answer within 15 s.',
        deviceCount: 0,
      },
    )

    render(<OnboardingMount />)

    expect(await screen.findByTestId('demo-content-progress')).toBeInTheDocument()
    await queryClient.invalidateQueries({ queryKey: queryKeys.demoContentLatest })
    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent('did not answer within 15 s')
    expect(reads.count).toBeGreaterThanOrEqual(2)
  })

  it('shows an outcome that ended before this load, and keeps a dismissal across loads', async () => {
    serveLatest(onboardingFailure)

    const first = render(<OnboardingMount />)
    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent('not found on the cluster')

    const user = setupUser()
    await user.click(within(result).getByRole('button', { name: /close/i }))
    await waitFor(() => expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument())
    first.unmount()
    queryClient.clear()

    render(<OnboardingMount />)

    await waitFor(() => expect(queryClient.getQueryData(queryKeys.demoContentLatest)).toBeDefined())
    expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument()
  })

  it('replaces an undismissed failure with the later run that succeeded', async () => {
    serveLatest(onboardingFailure)
    const first = render(<OnboardingMount />)
    expect(await screen.findByTestId('demo-content-result')).toHaveTextContent('not found on the cluster')
    first.unmount()
    queryClient.clear()

    serveLatest({ runId: RESEED_RUN, state: 'succeeded', outcome: 'seeded', detail: 'Ready.', deviceCount: 4 })
    render(<OnboardingMount />)

    const result = await screen.findByTestId('demo-content-result')
    expect(result).toHaveTextContent(/Demo content ready/i)
    expect(result).not.toHaveTextContent('not found on the cluster')
  })

  it('hides a finished run by itself and does not bring it back on the next load', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      serveLatest({ runId: RESEED_RUN, state: 'succeeded', outcome: 'seeded', detail: 'Ready.', deviceCount: 4 })
      const first = render(<OnboardingMount />)
      expect(await screen.findByTestId('demo-content-result')).toHaveTextContent(/Demo content ready/i)

      act(() => {
        vi.advanceTimersByTime(10_000)
      })

      await waitFor(() => expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument())
      first.unmount()
      queryClient.clear()
      render(<OnboardingMount />)
      await waitFor(() => expect(queryClient.getQueryData(queryKeys.demoContentLatest)).toBeDefined())
      expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps a finished run that a drawer covers when it would hide, and does not count it as seen', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      serveLatest({ runId: RESEED_RUN, state: 'succeeded', outcome: 'seeded', detail: 'Ready.', deviceCount: 4 })
      const first = render(
        <>
          <OnboardingMount />
          <Drawer open anchor="right">
            <button type="button">Create scene</button>
          </Drawer>
        </>,
      )
      await screen.findByTestId('demo-content-result')

      act(() => {
        vi.advanceTimersByTime(10_000)
      })

      expect(screen.getByTestId('demo-content-result')).toBeInTheDocument()
      first.unmount()
      queryClient.clear()
      render(<OnboardingMount />)
      expect(await screen.findByTestId('demo-content-result')).toHaveTextContent(/Demo content ready/i)
    } finally {
      vi.useRealTimers()
    }
  })

  it('hides a finished run once the drawer that covered it has closed', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      serveLatest({ runId: RESEED_RUN, state: 'succeeded', outcome: 'seeded', detail: 'Ready.', deviceCount: 4 })
      render(
        <>
          <OnboardingMount />
          <ClosableDrawer />
        </>,
      )
      await screen.findByTestId('demo-content-result')
      act(() => {
        vi.advanceTimersByTime(10_000)
      })

      fireEvent.click(screen.getByRole('button', { name: 'Close drawer' }))
      await waitFor(() => expect(screen.queryByRole('button', { name: 'Close drawer' })).not.toBeInTheDocument())
      expect(screen.getByTestId('demo-content-result')).toBeInTheDocument()
      act(() => {
        vi.advanceTimersByTime(10_000)
      })

      await waitFor(() => expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument())
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps a run in progress on screen', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      serveLatest({ runId: ONBOARDING_RUN, state: 'running', deviceCount: 0 })
      render(<OnboardingMount />)
      expect(await screen.findByTestId('demo-content-progress')).toBeInTheDocument()

      act(() => {
        vi.advanceTimersByTime(60_000)
      })

      expect(screen.getByTestId('demo-content-progress')).toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('sits beneath an open drawer, so the drawer\'s buttons stay clickable', async () => {
    serveLatest({ runId: ONBOARDING_RUN, state: 'running', deviceCount: 0 })
    render(
      <>
        <OnboardingMount />
        <Drawer open anchor="right" data-testid="scene-drawer">
          <button type="button">Create scene</button>
        </Drawer>
      </>,
    )
    await screen.findByTestId('demo-content-progress')

    const toastLayer = Number(getComputedStyle(screen.getByTestId('demo-content-toast')).zIndex)
    const drawerLayer = Number(getComputedStyle(screen.getByTestId('scene-drawer')).zIndex)
    expect(Number.isFinite(toastLayer) && Number.isFinite(drawerLayer)).toBe(true)
    expect(toastLayer).toBeLessThan(drawerLayer)
  })

  it('reads no demo run for a person who cannot manage the home', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser([]) })
    const reads = serveLatest(onboardingFailure)

    render(<OnboardingMount />)

    await waitFor(() => expect(apiClient.users.getOnboardingStatus).toHaveBeenCalled())
    expect(reads.count).toBe(0)
    expect(screen.queryByTestId('demo-content-result')).not.toBeInTheDocument()
  })
})
