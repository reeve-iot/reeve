import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import type { Helper } from '../../contracts/helperContracts'
import { HelperFormDialog } from './HelperFormDialog'

const rate: Helper = {
  id: '11111111-1111-4111-8111-111111111111',
  type: 'Number',
  name: 'rate',
  displayName: 'Rate',
  valueJson: '1.5',
  configJson: JSON.stringify({ min: 1.125, max: 10 }),
  attachedToLogicalDeviceId: null,
  createdAtUtc: '2026-01-01T00:00:00Z',
  updatedAtUtc: '2026-01-01T00:00:00Z',
}

describe('HelperFormDialog number bounds', () => {
  it('opens stored bounds unchanged, refuses unreadable text, and saves a typed comma decimal', async () => {
    const user = setupUser()
    const onSubmitUpdate = vi.fn()
    render(
      <HelperFormDialog
        open
        mode="edit"
        initial={rate}
        isPending={false}
        onClose={() => {}}
        onSubmitCreate={() => {}}
        onSubmitUpdate={onSubmitUpdate}
      />,
    )
    expect(screen.getByRole('textbox', { name: 'Min' })).toHaveValue('1.125')
    const max = screen.getByRole('textbox', { name: 'Max' })

    await user.clear(max)
    await user.type(max, '1.2.3')
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled()

    await user.clear(max)
    await user.type(max, '20,5')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(JSON.parse(onSubmitUpdate.mock.calls[0][0].configJson)).toEqual({ min: 1.125, max: 20.5 })
  })
})
