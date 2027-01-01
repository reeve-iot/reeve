import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import type { Helper } from '../../../contracts/helperContracts'
import { render } from '../../../test/render'
import { stubBrowserLocale } from '../../../test/browserLocale'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { HelperNumberWidget } from './HelperNumberWidget'

stubBrowserLocale('de-DE')

const HELPER_ID = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const helper = (value: string): Helper => ({
  id: HELPER_ID,
  type: 'Number',
  name: 'thermostat',
  displayName: 'Thermostat',
  valueJson: value,
  configJson: '{}',
  attachedToLogicalDeviceId: null,
  createdAtUtc: '2026-05-21T10:00:00Z',
  updatedAtUtc: '2026-05-21T10:00:00Z',
})

beforeEach(() => {
  useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('HelperNumberWidget input in a browser that groups with "."', () => {
  it('refuses a typed "1.500" instead of setting 1.5, and sets the comma reading', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.helpers, 'list').mockResolvedValue([helper('21.5')])
    const setValue = vi.spyOn(apiClient.helpers, 'setValue').mockResolvedValue(helper('1.5'))
    render(<HelperNumberWidget widget={{ type: 'helperNumber', helperId: HELPER_ID }} />)
    const input = (await screen.findByTestId('helper-number-input-thermostat')).querySelector('input') as HTMLInputElement
    expect(input).toHaveValue('21,5')

    await user.clear(input)
    await user.type(input, '1.500')
    await user.tab()

    expect(screen.getByText(/"1\.500" is ambiguous/)).toBeInTheDocument()
    expect(setValue).not.toHaveBeenCalled()

    await user.clear(input)
    await user.type(input, '1,5')
    await user.tab()

    await waitFor(() => expect(setValue).toHaveBeenCalledWith(HELPER_ID, { valueJson: '1.5' }))
  })
})
