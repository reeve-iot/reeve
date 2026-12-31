import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, screen, waitFor } from '@testing-library/react'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { BasicAutomationsPage } from './BasicAutomationsPage'

const MORNING_ID = '11111111-1111-4111-8111-111111111111'
const HOLIDAY_ID = '22222222-2222-4222-8222-222222222222'

const automation = (id: string, name: string, isEnabled = true) => ({
  id,
  name,
  description: `${name} description`,
  folderId: null,
  workflowId: '33333333-3333-4333-8333-333333333333',
  workflowName: 'wf-internal-name',
  isEnabled,
  isSwitchedOn: isEnabled,
  holds: [] as { reason: string; detail: string | null; placedAtUtc: string }[],
  isDebugMode: false,
  triggerCount: 2,
  updatedAtUtc: '2026-08-05T10:00:00.000Z',
})

function renderPage() {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <QueryClientProvider client={client}>
      <BasicAutomationsPage />
    </QueryClientProvider>,
  )
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('BasicAutomationsPage', () => {
  it('marks an automation that uses something that was removed', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automation(MORNING_ID, 'Morning routine'), brokenTriggerCount: 0, missingReferenceCount: 1 },
      { ...automation(HOLIDAY_ID, 'Holiday mode'), brokenTriggerCount: 0, missingReferenceCount: 0 },
    ] as never)

    renderPage()

    const rows = await screen.findAllByTestId('basic-automation-row')
    expect(rows[0]).toHaveTextContent('Uses something that was removed')
    expect(rows[1]).not.toHaveTextContent('removed')
  })

  it('lists the automations with an on/off control each', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      automation(MORNING_ID, 'Morning routine'),
      automation(HOLIDAY_ID, 'Holiday mode', false),
    ] as never)

    renderPage()

    expect(await screen.findByText('Morning routine')).toBeInTheDocument()
    expect(screen.getByText('Holiday mode')).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Turn off Morning routine' })).toBeChecked()
    expect(screen.getByRole('switch', { name: 'Turn on Holiday mode' })).not.toBeChecked()
  })

  it('keeps a held automation switched on, says why, and lets the resident switch it off', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      { ...automation(MORNING_ID, 'Morning routine', false), isSwitchedOn: true,
        holds: [{ reason: 'device removed', detail: 'Kitchen lamp', placedAtUtc: '2026-08-05T10:00:00Z' }] },
    ] as never)
    const setEnabled = vi.spyOn(apiClient.automations, 'setEnabled').mockResolvedValue({} as never)

    renderPage()

    const toggle = await screen.findByRole('switch', { name: 'Turn off Morning routine' })
    expect(toggle).toBeChecked()
    expect(toggle).toHaveAccessibleDescription(/On hold because a device it uses was removed\..*Kitchen lamp/)
    expect(document.getElementById(toggle.getAttribute('aria-describedby')!)).not.toHaveAccessibleName()
    await user.click(toggle)
    await waitFor(() => expect(setEnabled).toHaveBeenCalledWith(MORNING_ID, { isEnabled: false }))
  })

  it('removes the hold once the server says the cause ended', async () => {
    useAuthStore.getState().setAuthenticated(buildUser(['automations.manage']))
    let holds = [{ reason: 'device model', detail: null, placedAtUtc: '2026-08-05T10:00:00Z' }]
    vi.spyOn(apiClient.automations, 'list').mockImplementation(async () => [{ ...automation(MORNING_ID, 'Morning routine'), holds }] as never)
    renderPage()
    expect(await screen.findByText('On hold because a device it uses changed.')).toBeInTheDocument()

    holds = []
    const connection = (globalThis as Record<string, unknown>).__lastSignalRConn as { on: { mock: { calls: Array<[string, (payload: unknown) => void]> } } }
    act(() => connection.on.mock.calls.find((call) => call[0] === 'AlertsChanged')![1]({ alertId: MORNING_ID }))

    await waitFor(() => expect(screen.queryByText('On hold because a device it uses changed.')).not.toBeInTheDocument())
  })

  it('turns an automation off through the same endpoint Advanced uses', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      automation(MORNING_ID, 'Morning routine'),
    ] as never)
    const setEnabled = vi
      .spyOn(apiClient.automations, 'setEnabled')
      .mockResolvedValue({} as never)

    renderPage()
    await screen.findByText('Morning routine')

    await user.click(screen.getByRole('switch', { name: 'Turn off Morning routine' }))

    await waitFor(() => expect(setEnabled).toHaveBeenCalledTimes(1))
    expect(setEnabled.mock.calls[0]?.[0]).toBe(MORNING_ID)
    expect(setEnabled.mock.calls[0]?.[1]).toEqual({ isEnabled: false })
  })

  it('tells the resident when the change did not take', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      automation(MORNING_ID, 'Morning routine'),
    ] as never)
    vi.spyOn(apiClient.automations, 'setEnabled').mockRejectedValue(new Error('403'))

    renderPage()
    await screen.findByText('Morning routine')
    await user.click(screen.getByRole('switch', { name: 'Turn off Morning routine' }))

    expect(await screen.findByText('That could not be changed. Please try again.')).toBeInTheDocument()
  })

  it('renders an empty state', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([] as never)

    renderPage()

    expect(await screen.findByText('No automations yet')).toBeInTheDocument()
  })

  it('says so when the list cannot be loaded', async () => {
    vi.spyOn(apiClient.automations, 'list').mockRejectedValue(new Error('nope'))

    renderPage()

    expect(await screen.findByText('Automations could not be loaded.')).toBeInTheDocument()
  })

  it('offers no authoring control, no folders and no run history', async () => {
    vi.spyOn(apiClient.automations, 'list').mockResolvedValue([
      automation(MORNING_ID, 'Morning routine'),
    ] as never)
    const listFolders = vi.spyOn(apiClient.automationFolders, 'list')

    renderPage()
    await screen.findByText('Morning routine')

    for (const name of [/new automation/i, /new folder/i, /^edit$/i, /^delete$/i, /^run$/i, /history/i]) {
      expect(screen.queryByRole('button', { name })).not.toBeInTheDocument()
    }
    expect(screen.queryByRole('tab')).not.toBeInTheDocument()
    expect(listFolders).not.toHaveBeenCalled()
    expect(screen.queryByText('wf-internal-name')).not.toBeInTheDocument()
  })
})
