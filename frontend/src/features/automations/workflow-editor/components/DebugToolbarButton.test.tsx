import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../../test/userEvent'
import { render } from '../../../../test/render'
import { DebugToolbarButton } from './DebugToolbarButton'

describe('DebugToolbarButton', () => {
  const mockOnStart = vi.fn()
  const mockOnStop = vi.fn()

  beforeEach(() => {
    mockOnStart.mockClear()
    mockOnStop.mockClear()
  })

  it('shows start button when inactive', () => {
    render(
      <DebugToolbarButton
        isActive={false}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
      />,
    )
    expect(screen.getByTestId('workflow-debug-start-button')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-debug-stop-button')).not.toBeInTheDocument()
  })

  it('shows stop button when active', () => {
    render(
      <DebugToolbarButton
        isActive={true}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
      />,
    )
    expect(screen.getByTestId('workflow-debug-stop-button')).toBeInTheDocument()
    expect(screen.queryByTestId('workflow-debug-start-button')).not.toBeInTheDocument()
  })

  it('shows loading spinner when isLoading is true', () => {
    render(
      <DebugToolbarButton
        isActive={false}
        isLoading={true}
        onStart={mockOnStart}
        onStop={mockOnStop}
      />,
    )
    expect(screen.queryByTestId('workflow-debug-start-button')).not.toBeInTheDocument()
    expect(screen.queryByTestId('workflow-debug-stop-button')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Debug session loading/i })).toBeInTheDocument()
  })

  it('calls onStart when start button clicked', async () => {
    const user = setupUser()
    render(
      <DebugToolbarButton
        isActive={false}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
      />,
    )
    await user.click(screen.getByTestId('workflow-debug-start-button'))
    expect(mockOnStart).toHaveBeenCalledOnce()
    expect(mockOnStop).not.toHaveBeenCalled()
  })

  it('calls onStop when stop button clicked', async () => {
    const user = setupUser()
    render(
      <DebugToolbarButton
        isActive={true}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
      />,
    )
    await user.click(screen.getByTestId('workflow-debug-stop-button'))
    expect(mockOnStop).toHaveBeenCalledOnce()
    expect(mockOnStart).not.toHaveBeenCalled()
  })

  it('start button is disabled when disabled prop is true', () => {
    render(
      <DebugToolbarButton
        isActive={false}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
        disabled={true}
      />,
    )
    expect(screen.getByTestId('workflow-debug-start-button')).toBeDisabled()
  })

  it('start button is enabled when disabled is false', () => {
    render(
      <DebugToolbarButton
        isActive={false}
        isLoading={false}
        onStart={mockOnStart}
        onStop={mockOnStop}
        disabled={false}
      />,
    )
    expect(screen.getByTestId('workflow-debug-start-button')).not.toBeDisabled()
  })
})
