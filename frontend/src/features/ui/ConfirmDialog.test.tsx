import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { ConfirmDialog } from './ConfirmDialog'

describe('ConfirmDialog', () => {
  it('renders title and message when open', () => {
    render(
      <ConfirmDialog
        open
        title="Delete item"
        message="Are you sure you want to delete this item?"
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    expect(screen.getByText('Delete item')).toBeInTheDocument()
    expect(screen.getByText('Are you sure you want to delete this item?')).toBeInTheDocument()
  })

  it('does not render content when closed', () => {
    render(
      <ConfirmDialog
        open={false}
        title="Delete item"
        message="Are you sure?"
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    expect(screen.queryByText('Delete item')).not.toBeInTheDocument()
  })

  it('calls onConfirm when confirm button is clicked', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    const onCancel = vi.fn()

    render(
      <ConfirmDialog
        open
        title="Delete"
        message="Are you sure?"
        confirmLabel="Delete it"
        onConfirm={onConfirm}
        onCancel={onCancel}
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Delete it' }))

    expect(onConfirm).toHaveBeenCalledTimes(1)
    expect(onCancel).not.toHaveBeenCalled()
  })

  it('calls onCancel when cancel button is clicked', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    const onCancel = vi.fn()

    render(
      <ConfirmDialog
        open
        title="Delete"
        message="Are you sure?"
        onConfirm={onConfirm}
        onCancel={onCancel}
      />,
    )

    await user.click(screen.getByRole('button', { name: 'Cancel' }))

    expect(onCancel).toHaveBeenCalledTimes(1)
    expect(onConfirm).not.toHaveBeenCalled()
  })

  it('uses error color on confirm button by default (destructive=true)', () => {
    render(
      <ConfirmDialog
        open
        title="Delete"
        message="Are you sure?"
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    const confirmBtn = screen.getByRole('button', { name: 'Confirm' })
    expect(confirmBtn.className).toMatch(/colorError/)
  })

  it('uses primary color when destructive=false', () => {
    render(
      <ConfirmDialog
        open
        title="Publish"
        message="Publish this item?"
        destructive={false}
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    const confirmBtn = screen.getByRole('button', { name: 'Confirm' })
    expect(confirmBtn.className).not.toMatch(/colorError/)
  })

  it('disables both buttons and prevents double-submit while busy', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    const onConfirm = vi.fn()
    const onCancel = vi.fn()

    render(
      <ConfirmDialog
        open
        busy
        title="Delete"
        message="Are you sure?"
        confirmLabel="Delete it"
        onConfirm={onConfirm}
        onCancel={onCancel}
      />,
    )

    const confirmBtn = screen.getByRole('button', { name: /Delete it/ })
    const cancelBtn = screen.getByRole('button', { name: 'Cancel' })
    expect(confirmBtn).toBeDisabled()
    expect(cancelBtn).toBeDisabled()

    await user.click(confirmBtn)
    expect(onConfirm).not.toHaveBeenCalled()
  })

  it('confirm button is enabled when busy is omitted (default false)', () => {
    render(
      <ConfirmDialog
        open
        title="Delete"
        message="Are you sure?"
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    expect(screen.getByRole('button', { name: 'Confirm' })).toBeEnabled()
  })

  it('renders custom confirm and cancel labels', () => {
    render(
      <ConfirmDialog
        open
        title="Rollback"
        message="Roll back to version 3?"
        confirmLabel="Yes, rollback"
        cancelLabel="Keep current"
        onConfirm={vi.fn()}
        onCancel={vi.fn()}
      />,
    )

    expect(screen.getByRole('button', { name: 'Yes, rollback' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Keep current' })).toBeInTheDocument()
  })

  it('describes the dialog by its message and children, so a screen reader announces both', () => {
    render(
      <ConfirmDialog open title="Remove" message="This removes it." onConfirm={vi.fn()} onCancel={vi.fn()}>
        <p>The plugin says more.</p>
      </ConfirmDialog>,
    )

    expect(screen.getByRole('dialog')).toHaveAccessibleDescription('This removes it. The plugin says more.')
  })
})
