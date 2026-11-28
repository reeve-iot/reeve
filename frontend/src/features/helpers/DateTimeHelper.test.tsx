import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import {
  epochSecondsToLocalInputValue,
  type Helper,
  localInputValueToEpochSeconds,
  supportedHelperTypes,
} from '../../contracts/helperContracts'
import { render } from '../../test/render'
import { HelpersPage } from './HelpersPage'

const NOW = '2026-05-21T10:00:00Z'

function makeInstantHelper(overrides: Partial<Helper> = {}): Helper {
  return {
    id: '33333333-3333-4333-8333-333333333333',
    type: 'DateTime',
    name: 'holiday_until',
    displayName: 'Holiday until',
    valueJson: '1798135200',
    configJson: '{"precision":"minute"}',
    attachedToLogicalDeviceId: null,
    createdAtUtc: NOW,
    updatedAtUtc: NOW,
    ...overrides,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('DateTime helper', () => {
  it('round-trips a local picker value through Unix seconds', () => {
    const roundTripped = epochSecondsToLocalInputValue(
      String(localInputValueToEpochSeconds('2026-12-24T18:00')),
    )
    expect(roundTripped).toBe('2026-12-24T18:00')
  })

  it('refuses a picker value that is not a real instant', () => {
    expect(localInputValueToEpochSeconds('')).toBeNull()
    expect(localInputValueToEpochSeconds('not a date')).toBeNull()
  })

  it('renders the stored seconds as a readable instant, not as a bare number', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([makeInstantHelper()])

    render(<HelpersPage />)

    const row = await screen.findByTestId('helper-row-holiday_until')
    expect(row).not.toHaveTextContent('1798135200')
    expect(row).toHaveTextContent(/Dec 2[34],( 2026,)? \d{2}:\d{2}/)
  })

  it('is offered as a creatable type', () => {
    expect(supportedHelperTypes).toContain('DateTime')
    expect(supportedHelperTypes as readonly string[]).not.toContain('Schedule')
  })

  it('submits the picked instant as Unix seconds', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([])
    const create = vi.spyOn(apiClient.helpers, 'create').mockResolvedValue(makeInstantHelper())

    render(<HelpersPage />)

    await user.click(await screen.findByTestId('create-helper-button'))

    const dialog = await screen.findByRole('dialog')
    fireEvent.mouseDown(within(dialog).getByRole('combobox', { name: /type/i }))
    await user.click(await screen.findByRole('option', { name: 'DateTime' }))

    await user.type(within(dialog).getByLabelText('Name (slug)'), 'holiday_until')
    await user.type(within(dialog).getByLabelText('Display name'), 'Holiday until')
    fireEvent.change(screen.getByLabelText('initial instant'), { target: { value: '2026-12-24T18:00' } })

    await user.click(within(dialog).getByRole('button', { name: /^create$/i }))

    await waitFor(() => expect(create).toHaveBeenCalled())
    const payload = create.mock.calls[0][0]
    expect(payload.type).toBe('DateTime')
    expect(payload.valueJson).toBe(String(Math.floor(new Date('2026-12-24T18:00').getTime() / 1000)))
    expect(JSON.parse(payload.configJson ?? '{}')).toEqual({ precision: 'minute' })
  })
})
