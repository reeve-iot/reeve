import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it } from 'vitest'
import { PendingApprovalBadge } from '../PendingApprovalBadge'

afterEach(() => cleanup())

describe('PendingApprovalBadge', () => {
  it('renders the badge with the correct label', () => {
    render(<PendingApprovalBadge version="2.1.0" />)
    const chip = screen.getByTestId('pending-approval-badge')
    expect(chip).toBeDefined()
    expect(chip.textContent).toContain('Awaiting approval')
  })

  it('reveals a tooltip containing the parked version on hover', async () => {
    const user = setupUser()
    render(<PendingApprovalBadge version="2.1.0" />)
    const chip = screen.getByTestId('pending-approval-badge')
    await user.hover(chip)
    const tooltip = await screen.findByText(/2\.1\.0/)
    expect(tooltip).toBeDefined()
  })
})
