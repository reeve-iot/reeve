import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { screen, waitFor, within } from '@testing-library/react'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { BasicScenesPage } from './BasicScenesPage'

const MORNING_ID = '11111111-1111-4111-8111-111111111111'
const HOLIDAY_ID = '22222222-2222-4222-8222-222222222222'

const scene = (id: string, name: string, isEnabled = true) => ({
  id,
  name,
  description: `${name} description`,
  icon: null,
  color: null,
  isEnabled,
  actionCount: 3,
  lastActivatedAtUtc: null,
})

function renderPage() {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <BasicScenesPage />
    </QueryClientProvider>,
  )
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('BasicScenesPage', () => {
  it('marks a scene with actions on removed devices', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      { ...scene(MORNING_ID, 'Good Morning'), missingDeviceActionCount: 1 },
      { ...scene(HOLIDAY_ID, 'Holiday'), missingDeviceActionCount: 0 },
    ] as never)

    renderPage()

    const cards = await screen.findAllByTestId('basic-scene-card')
    expect(cards[0]).toHaveTextContent('1 action on a removed device')
    expect(cards[1]).not.toHaveTextContent('removed')
  })

  it('lists the scenes with an Activate control each', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      scene(MORNING_ID, 'Good Morning'),
      scene(HOLIDAY_ID, 'Holiday'),
    ] as never)

    renderPage()

    expect(await screen.findByText('Good Morning')).toBeInTheDocument()
    expect(screen.getByText('Holiday')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Activate Good Morning' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Activate Holiday' })).toBeEnabled()
  })

  it('activates the scene the resident pressed, and only that one', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      scene(MORNING_ID, 'Good Morning'),
      scene(HOLIDAY_ID, 'Holiday'),
    ] as never)
    const activate = vi
      .spyOn(apiClient.scenes, 'activate')
      .mockResolvedValue({ dispatchedActionCount: 1, skippedActions: [] } as never)

    renderPage()
    await screen.findByText('Good Morning')

    await user.click(screen.getByRole('button', { name: 'Activate Holiday' }))

    await waitFor(() => expect(activate).toHaveBeenCalledTimes(1))
    expect(activate.mock.calls[0]?.[0]).toBe(HOLIDAY_ID)
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Scene activated')
    const holidayCard = screen.getAllByTestId('basic-scene-card').find((card) => within(card).queryByText('Holiday'))
    expect(holidayCard).toContainElement(status)
  })

  it('says which devices were offline and which did not carry out the command', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([scene(MORNING_ID, 'Good Morning')] as never)
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 1,
      skippedActions: [
        { deviceId: 'lamp', reason: 'DeviceOffline' },
        { deviceId: 'lamp', reason: 'DeviceOffline' },
        { deviceId: 'blind', reason: 'CommandFailed' },
      ],
    } as never)

    renderPage()
    await screen.findByText('Good Morning')
    await user.click(screen.getByRole('button', { name: 'Activate Good Morning' }))

    expect(await screen.findByText('Scene partly activated — 1 device offline, 1 device did not carry out the command')).toBeInTheDocument()
  })

  it('does not call a scene activated when no device took its action', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([scene(MORNING_ID, 'Good Morning')] as never)
    vi.spyOn(apiClient.scenes, 'activate').mockResolvedValue({
      dispatchedActionCount: 0,
      skippedActions: [{ deviceId: 'lamp', reason: 'CommandFailed' }],
    } as never)

    renderPage()
    await screen.findByText('Good Morning')
    await user.click(screen.getByRole('button', { name: 'Activate Good Morning' }))

    expect(await screen.findByText('Scene not activated — 1 device did not carry out the command')).toBeInTheDocument()
  })

  it('reports a failed activation instead of looking like it worked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([scene(MORNING_ID, 'Good Morning')] as never)
    vi.spyOn(apiClient.scenes, 'activate').mockRejectedValue(new Error('boom'))

    renderPage()
    await screen.findByText('Good Morning')
    await user.click(screen.getByRole('button', { name: 'Activate Good Morning' }))

    expect(await screen.findByText('Scene could not be activated')).toBeInTheDocument()
  })

  it('shows a disabled scene but does not offer to run it', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      scene(HOLIDAY_ID, 'Holiday', false),
    ] as never)

    renderPage()

    expect(await screen.findByText('Holiday')).toBeInTheDocument()
    expect(screen.getByText('Disabled')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Activate Holiday' })).toBeDisabled()
  })

  it('renders an empty state that does not invite authoring', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([] as never)

    renderPage()

    expect(await screen.findByText('No scenes yet')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /create/i })).not.toBeInTheDocument()
  })

  it('says so when the list cannot be loaded', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockRejectedValue(new Error('nope'))

    renderPage()

    expect(await screen.findByText('Scenes could not be loaded.')).toBeInTheDocument()
  })

  it('offers no authoring control of any kind', async () => {
    vi.spyOn(apiClient.scenes, 'list').mockResolvedValue([
      scene(MORNING_ID, 'Good Morning'),
      scene(HOLIDAY_ID, 'Holiday', false),
    ] as never)

    renderPage()
    await screen.findByText('Good Morning')

    for (const name of [
      /new scene/i,
      /^edit good morning$/i,
      /^delete good morning$/i,
      /^preview good morning$/i,
    ]) {
      expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    }
    expect(screen.queryByRole('switch')).not.toBeInTheDocument()
    expect(screen.queryByText(/3 actions/i)).not.toBeInTheDocument()
  })
})
