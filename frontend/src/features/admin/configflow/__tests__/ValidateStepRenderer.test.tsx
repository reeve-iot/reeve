import { act, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { ValidateStepRenderer } from '../ValidateStepRenderer'
import { theme } from '../../../../lib/theme'
import type { ConfigFlowStep } from '../../../../contracts/generated/configFlow'

function buildStep(overrides: Partial<ConfigFlowStep> = {}): ConfigFlowStep {
  return {
    id: 'probe',
    title: 'Verifying webhook…',
    description: 'Contacting Discord…',
    mode: 'Validate',
    allowBack: false,
    ...overrides,
  }
}

function renderWithTheme(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

describe('ValidateStepRenderer', () => {
  it('calls onSubmit exactly once on mount with empty answers (auto-submit)', () => {
    const onSubmit = vi.fn()
    const step = buildStep()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={onSubmit}
        onCancel={() => {}}
      />,
    )

    expect(onSubmit).toHaveBeenCalledTimes(1)
    expect(onSubmit).toHaveBeenCalledWith({})
  })

  it('does NOT render a Continue button (user should never need to click)', () => {
    const step = buildStep()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={() => {}}
        onCancel={() => {}}
      />,
    )

    expect(screen.queryByRole('button', { name: /continue/i })).toBeNull()
  })

  it('renders a Cancel button', () => {
    const step = buildStep()
    const onCancel = vi.fn()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={() => {}}
        onCancel={onCancel}
      />,
    )

    expect(screen.getByRole('button', { name: /cancel/i })).toBeInTheDocument()
  })

  it('renders a Back button when onBack is provided', () => {
    const step = buildStep()
    const onBack = vi.fn()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={() => {}}
        onBack={onBack}
        onCancel={() => {}}
      />,
    )

    expect(screen.getByRole('button', { name: /back/i })).toBeInTheDocument()
  })

  it('does NOT render a Back button when onBack is absent', () => {
    const step = buildStep()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={() => {}}
        onCancel={() => {}}
      />,
    )

    expect(screen.queryByRole('button', { name: /back/i })).toBeNull()
  })

  it('renders description text when present', () => {
    const step = buildStep({ description: 'Contacting Discord…' })

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={() => {}}
        onCancel={() => {}}
      />,
    )

    expect(screen.getByText('Contacting Discord…')).toBeInTheDocument()
  })

  it('shows Validating... text when isPending is true', () => {
    const step = buildStep()

    renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={true}
        onSubmit={() => {}}
        onCancel={() => {}}
      />,
    )

    expect(screen.getByText('Validating...')).toBeInTheDocument()
  })

  it('calls onSubmit only once even across re-renders (no double-submit)', () => {
    const onSubmit = vi.fn()
    const step = buildStep()

    const { rerender } = renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={onSubmit}
        onCancel={() => {}}
      />,
    )

    rerender(
      <ThemeProvider theme={theme}>
        <ValidateStepRenderer
          step={step}
          isPending={true}
          onSubmit={onSubmit}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )

    expect(onSubmit).toHaveBeenCalledTimes(1)
  })

  it('does not fire onSubmit after unmount', () => {
    vi.useFakeTimers()
    const onSubmit = vi.fn()
    const step = buildStep()

    const { unmount } = renderWithTheme(
      <ValidateStepRenderer
        step={step}
        isPending={false}
        onSubmit={onSubmit}
        onCancel={() => {}}
      />,
    )

    unmount()
    act(() => {
      vi.advanceTimersByTime(5000)
    })

    expect(onSubmit).toHaveBeenCalledTimes(1)
    vi.useRealTimers()
  })
})
