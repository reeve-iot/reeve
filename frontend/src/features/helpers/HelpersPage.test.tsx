import { fireEvent, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import type { Helper } from '../../contracts/helperContracts'
import { render } from '../../test/render'
import { HelpersPage } from './HelpersPage'

const NOW = '2026-05-21T10:00:00Z'

function makeHelper(overrides: Partial<Helper> = {}): Helper {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    type: 'Boolean',
    name: 'vacation_mode',
    displayName: 'Vacation Mode',
    valueJson: 'false',
    configJson: '{}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
    ...overrides,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('HelpersPage', () => {
  it('renders the helpers page with a helper in the list', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeHelper()])

    render(<HelpersPage />)

    expect(await screen.findByText('Helpers')).toBeInTheDocument()
    expect(await screen.findByTestId('helper-row-vacation_mode')).toBeInTheDocument()
    expect(screen.getByText('Vacation Mode')).toBeInTheDocument()
    expect(screen.getByText('Boolean')).toBeInTheDocument()
  })

  it('renders the helper value unwrapped (false, not the {"value":false} envelope)', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([
      makeHelper({ name: 'vacation_mode', valueJson: '{"value":false}' }),
    ])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-vacation_mode')
    expect(row).toHaveTextContent('Current value: false')
    expect(row.textContent).not.toContain('{"value":false}')
  })

  it('renders a counter helper value unwrapped (0, not {"value":0})', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([
      makeHelper({ type: 'Counter', name: 'party_counter', valueJson: '{"value":0}' }),
    ])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-party_counter')
    expect(row).toHaveTextContent('Current value: 0')
    expect(row.textContent).not.toContain('{"value":0}')
  })

  it('shows empty state when no helpers exist', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])

    render(<HelpersPage />)

    expect(await screen.findByText(/No helpers yet/i)).toBeInTheDocument()
  })

  it('shows Create helper button', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])

    render(<HelpersPage />)

    expect(await screen.findByTestId('create-helper-button')).toBeInTheDocument()
  })

  it('opens create dialog when Create helper button is clicked', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])

    render(<HelpersPage />)

    const createButton = await screen.findByTestId('create-helper-button')
    await user.click(createButton)

    expect(await screen.findByRole('heading', { name: /Create helper/i })).toBeInTheDocument()
    expect(screen.getByTestId('helper-type-select')).toBeInTheDocument()
  })

  it('create dialog flow: fill name, display name, submit', async () => {
    const user = setupUser()
    const mockHelper = makeHelper({ name: 'my_flag', displayName: 'My Flag' })

    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])
    const createSpy = vi.spyOn(apiClient.helpers, 'create').mockResolvedValue(mockHelper)

    render(<HelpersPage />)

    const createButton = await screen.findByTestId('create-helper-button')
    await user.click(createButton)

    const nameInput = await screen.findByLabelText(/Name \(slug\)/i)
    await user.type(nameInput, 'my_flag')

    const displayNameInput = screen.getByLabelText(/Display name/i)
    await user.type(displayNameInput, 'My Flag')

    const buttons = screen.getAllByRole('button', { name: /^create$/i })
    const submitButton = buttons[0]
    await user.click(submitButton)

    await waitFor(() => {
      expect(createSpy).toHaveBeenCalledWith(
        expect.objectContaining({
          name: 'my_flag',
          displayName: 'My Flag',
          type: 'Boolean',
        }),
      )
    })
  })

  it('offers every helper type as creatable, with no reserved slots left', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])

    render(<HelpersPage />)

    const createButton = await screen.findByTestId('create-helper-button')
    await user.click(createButton)

    await screen.findByRole('heading', { name: /Create helper/i })

    const typeSelectCombobox = await screen.findByRole('combobox')

    fireEvent.mouseDown(typeSelectCombobox)

    await waitFor(() => {
      const allOptions = document.querySelectorAll('[role="option"]')
      expect(allOptions.length).toBeGreaterThan(0)
    })

    const allOptions = Array.from(document.querySelectorAll('[role="option"]'))

    expect(allOptions.map(o => o.textContent?.trim())).toEqual(
      ['Boolean', 'Number', 'Counter', 'DateTime', 'ExpressionDerived'],
    )
    for (const option of allOptions) {
      const inner = option.querySelector('li') ?? option
      expect(inner.classList.contains('Mui-disabled')).toBe(false)
      expect(option.querySelector('.Mui-disabled')).toBeNull()
    }

    expect(allOptions.some(o => o.textContent?.includes('Schedule'))).toBe(false)
  })

  it('shows error when list fetch fails', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(new Error('Network error'))

    render(<HelpersPage />)

    await waitFor(() => {
      const alerts = document.querySelectorAll('[role="alert"]')
      const hasError = Array.from(alerts).some(el => el.textContent?.includes('Network error'))
      expect(hasError).toBe(true)
    }, { timeout: 5000 })
  })
})
