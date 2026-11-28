import { screen, waitFor, waitForElementToBeRemoved } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { render } from '../../test/render'
import { LinkedHelpersSection } from './LinkedHelpersSection'

const DEVICE_ID = '22222222-2222-4222-8222-222222222222'

afterEach(() => {
  vi.restoreAllMocks()
})

describe('LinkedHelpersSection', () => {
  it('renders nothing at all when the helpers read is forbidden (403)', async () => {
    const list = vi
      .spyOn(apiClient.helpers, 'list')
      .mockRejectedValue(new ApiError('Forbidden', 403))

    render(<LinkedHelpersSection deviceId={DEVICE_ID} deviceName="Kitchen Light" />)

    const heading = await screen.findByText(/^Linked helpers/)
    expect(list).toHaveBeenCalledWith(DEVICE_ID, expect.anything())

    await waitForElementToBeRemoved(heading, { timeout: 5000 })
    expect(screen.queryByRole('button', { name: /add helper/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(document.body.textContent).not.toMatch(/Forbidden/)
    expect(screen.queryByText(/no helpers attached/i)).not.toBeInTheDocument()
  })

  it('still shows the alert when the helpers read fails with a 500', async () => {
    vi.spyOn(apiClient.helpers, 'list').mockRejectedValue(
      new ApiError('Helper store unavailable.', 500),
    )

    render(<LinkedHelpersSection deviceId={DEVICE_ID} deviceName="Kitchen Light" />)

    await waitFor(
      () => {
        expect(screen.getByRole('alert')).toHaveTextContent('Helper store unavailable.')
      },
      { timeout: 5000 },
    )
    expect(screen.getByText(/^Linked helpers/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add helper/i })).toBeInTheDocument()
  })
})
