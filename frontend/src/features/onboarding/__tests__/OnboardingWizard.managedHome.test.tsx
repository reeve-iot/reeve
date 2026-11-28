import { act, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { setupUser } from '../../../test/userEvent'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { buildUser } from '../../../test/fixtures'
import { featureKeys } from '../../../contracts/featureKeys'
import { useAuthStore } from '../../auth/authStore'
import { OnboardingWizard } from '../OnboardingWizard'
import type { OnboardingStatusResponse } from '../../../contracts/generated/ops'

const suggestions: OnboardingStatusResponse = {
  shouldShow: true,
  suggestedTimezone: 'Etc/UTC',
  suggestedLocale: 'en-US',
  suggestedCurrency: 'EUR',
}

beforeEach(() => {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['home.manage', 'rooms.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] }),
  })
})

afterEach(() => {
  useAuthStore.setState({ status: 'unknown', user: null })
  queryClient.clear()
})

describe('OnboardingWizard — home managed by the deployment', () => {
  it('starts at the first room and offers no home fields', () => {
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} />)

    expect(screen.getByLabelText(/first room name/i)).toBeInTheDocument()
    expect(screen.queryByLabelText(/timezone/i)).not.toBeInTheDocument()
    expect(screen.queryByLabelText(/latitude/i)).not.toBeInTheDocument()
    expect(screen.queryByText('Home basics')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^back$/i })).not.toBeInTheDocument()
  })

  it('completes with the suggestions and never writes the home location', async () => {
    const user = setupUser()
    let completed: Record<string, unknown> | null = null
    let locationWrites = 0
    server.use(
      http.post('/api/users/me/onboarding/complete', async ({ request }) => {
        completed = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ demoRequested: false, demoStatus: 'skipped' })
      }),
      http.put('/api/home/location', () => {
        locationWrites += 1
        return HttpResponse.json({})
      }),
    )
    const onClose = vi.fn()
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={onClose} />)

    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByTestId('start-empty-card'))

    await waitFor(() => expect(onClose).toHaveBeenCalled())
    expect(completed).toMatchObject({ timezone: 'Etc/UTC', locale: 'en-US', currency: 'EUR' })
    expect(completed!.homeName).toBeUndefined()
    expect(locationWrites).toBe(0)
  })
})

describe('OnboardingWizard — the home becomes managed while the wizard is open', () => {
  function signInUnmanaged() {
    useAuthStore.setState({ user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true }) })
  }

  function flipToManaged() {
    act(() => {
      useAuthStore.setState({
        user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] }),
      })
    })
  }

  it('keeps showing the last step instead of a blank dialog', async () => {
    const user = setupUser()
    signInUnmanaged()
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} />)
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    expect(await screen.findByTestId('start-empty-card')).toBeInTheDocument()

    flipToManaged()

    expect(await screen.findByTestId('start-empty-card')).toBeInTheDocument()
  })

  it('answers a refused location write with the managed notice, not set-it-again-later', async () => {
    const user = setupUser()
    signInUnmanaged()
    server.use(
      http.post('/api/users/me/onboarding/complete', () => HttpResponse.json({ demoRequested: false, demoStatus: 'skipped' })),
      http.put('/api/home/location', () =>
        HttpResponse.json(
          { title: 'Conflict', status: 409, detail: 'managed', errorCode: 'feature_managed', feature: featureKeys.home },
          { status: 409 },
        ),
      ),
      http.get('/api/auth/me', () =>
        HttpResponse.json(buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] })),
      ),
    )
    const onToast = vi.fn()
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} onToast={onToast} />)
    await user.type(screen.getByRole('textbox', { name: 'Latitude' }), '52.5')
    await user.type(screen.getByRole('textbox', { name: 'Longitude' }), '13.25')
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByRole('button', { name: /continue/i }))
    await user.click(await screen.findByTestId('start-empty-card'))

    await waitFor(() => expect(onToast).toHaveBeenCalled())
    expect(onToast.mock.calls[0][0]).toMatch(/managed by the deployment/i)
    expect(onToast.mock.calls[0][0]).not.toMatch(/again later/i)
  })
})

describe('OnboardingWizard — home kept in the database', () => {
  it('still starts at the home basics', () => {
    useAuthStore.setState({ user: buildUser(['home.manage']) })
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} />)

    expect(screen.getByLabelText(/timezone/i)).toBeInTheDocument()
  })
})

describe('OnboardingWizard — the first room follows the rooms permission', () => {
  async function completeWithRoom(permissions: string[]) {
    const user = setupUser()
    let completed: Record<string, unknown> | null = null
    server.use(
      http.post('/api/users/me/onboarding/complete', async ({ request }) => {
        completed = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ demoRequested: false, demoStatus: 'skipped' })
      }),
    )
    useAuthStore.setState({ status: 'authenticated', user: buildUser(permissions, ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] }) })
    const onClose = vi.fn()
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={onClose} />)
    const roomField = screen.queryByLabelText(/first room name/i)
    if (roomField) {
      await user.type(roomField, 'Kitchen')
    }
    await user.click(screen.getByRole('button', { name: /continue/i }))
    await user.click(await screen.findByTestId('start-empty-card'))
    await waitFor(() => expect(onClose).toHaveBeenCalled())
    return completed as Record<string, unknown> | null
  }

  it('names the first room for a user who may manage rooms', async () => {
    const completed = await completeWithRoom(['home.manage', 'rooms.manage'])

    expect(completed!.firstRoomName).toBe('Kitchen')
  })

  it('offers no first room to a user who may not manage rooms and sends none', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [featureKeys.home] }) })
    render(<OnboardingWizard serverSuggestions={suggestions} onClose={vi.fn()} />)
    expect(screen.getByTestId('first-room-forbidden')).toBeInTheDocument()
    expect(screen.queryByLabelText(/first room name/i)).not.toBeInTheDocument()
  })

  it('completes without a room for a user who may not manage rooms', async () => {
    const completed = await completeWithRoom(['home.manage'])

    expect(completed!.firstRoomName).toBeUndefined()
  })
})
