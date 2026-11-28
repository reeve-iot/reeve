import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import type { BlueprintInputDefinition } from '../../contracts/blueprintContracts'
import { BlueprintInputForm } from './BlueprintInputForm'

const windowInput: BlueprintInputDefinition = {
  name: 'window',
  label: 'Active window',
  required: true,
  selector: { type: 'time_range' },
}

describe('TimeRangePicker helper text (Direction A UI contract)', () => {
  it('renders the permanent "End time must be on or after start time" hint when no error is provided', () => {
    render(
      <BlueprintInputForm
        inputs={[windowInput]}
        values={{ window: { start: '08:00', end: '22:00' } }}
        onChange={vi.fn()}
      />,
    )

    expect(
      screen.getByText(/end time must be on or after start time/i),
    ).toBeInTheDocument()
  })

  it('includes description text alongside the hint when input has a description', () => {
    const inputWithDesc: BlueprintInputDefinition = {
      ...windowInput,
      description: 'Automation active window',
    }

    render(
      <BlueprintInputForm
        inputs={[inputWithDesc]}
        values={{ window: { start: '08:00', end: '22:00' } }}
        onChange={vi.fn()}
      />,
    )

    expect(
      screen.getByText(/automation active window/i),
    ).toBeInTheDocument()
    expect(
      screen.getByText(/end time must be on or after start time/i),
    ).toBeInTheDocument()
  })

  it('shows the API error message when the error prop is provided', () => {
    render(
      <BlueprintInputForm
        inputs={[windowInput]}
        values={{ window: { start: '22:00', end: '06:00' } }}
        onChange={vi.fn()}
        errors={{ window: 'time_range.start_after_end' }}
      />,
    )

    expect(screen.getByText('time_range.start_after_end')).toBeInTheDocument()
  })

  it('hides the default hint when the error prop is provided', () => {
    render(
      <BlueprintInputForm
        inputs={[windowInput]}
        values={{ window: { start: '22:00', end: '06:00' } }}
        onChange={vi.fn()}
        errors={{ window: 'time_range.start_after_end' }}
      />,
    )

    expect(
      screen.queryByText(/end time must be on or after start time/i),
    ).not.toBeInTheDocument()
  })
})
