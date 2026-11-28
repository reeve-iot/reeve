import { describe, it, expect, vi } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { CancellationChainView } from './CancellationChainView'

describe('CancellationChainView', () => {
  it('renders nothing when supersededByExecutionId is null', () => {
    const { container } = render(
      <CancellationChainView supersededByExecutionId={null} />,
    )
    expect(container.firstChild).toBeNull()
  })

  it('renders nothing when supersededByExecutionId is undefined', () => {
    const { container } = render(
      <CancellationChainView />,
    )
    expect(container.firstChild).toBeNull()
  })

  it('renders a banner with short execution id when superseded', () => {
    const execId = 'a1b2c3d4-0000-0000-0000-000000000000'
    render(
      <CancellationChainView supersededByExecutionId={execId} />,
    )
    expect(screen.getByText(/Run superseded/i)).toBeInTheDocument()
    expect(screen.getByText(new RegExp(execId.slice(0, 8)))).toBeInTheDocument()
  })

  it('renders a link when onNavigateToExecution is provided', async () => {
    const execId = 'bb2c3d4e-1111-2222-3333-444444444444'
    const onNavigate = vi.fn()
    const user = setupUser()

    render(
      <CancellationChainView
        supersededByExecutionId={execId}
        onNavigateToExecution={onNavigate}
      />,
    )

    const link = screen.getByRole('button', { name: new RegExp(execId.slice(0, 8)) })
    expect(link).toBeInTheDocument()

    await user.click(link)
    expect(onNavigate).toHaveBeenCalledWith(execId)
  })

  it('renders plain text (no link) when no onNavigateToExecution', () => {
    const execId = 'cc3d4e5f-2222-3333-4444-555555555555'
    render(
      <CancellationChainView supersededByExecutionId={execId} />,
    )

    expect(screen.queryByRole('button', { name: new RegExp(execId.slice(0, 8)) })).not.toBeInTheDocument()
    expect(screen.getByText(new RegExp(execId.slice(0, 8)))).toBeInTheDocument()
  })

  it('shows "restart-mode" info text in the banner', () => {
    render(
      <CancellationChainView supersededByExecutionId="some-id-1234-5678-0000-000000000000" />,
    )
    expect(screen.getByText(/restart-mode concurrency policy/i)).toBeInTheDocument()
  })
})
