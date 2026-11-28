import { describe, it, expect, vi } from 'vitest'
import { fireEvent, screen, within } from '@testing-library/react'
import { render } from '../../../test/render'
import { ConcurrencySection, type ConcurrencySectionValue } from './ConcurrencySection'

function makeValue(overrides?: Partial<ConcurrencySectionValue>): ConcurrencySectionValue {
  return {
    mode: 'Single',
    maxConcurrentRuns: 1,
    maxQueuedRuns: 10,
    overflowBehavior: 'Drop',
    ...overrides,
  }
}

describe('ConcurrencySection', () => {
  it('renders only the mode dropdown when mode=Single', () => {
    const onChange = vi.fn()
    render(<ConcurrencySection value={makeValue({ mode: 'Single' })} onChange={onChange} />)

    expect(screen.getByTestId('concurrency-mode-select')).toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-max-concurrent-input')).not.toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-max-queued-input')).not.toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-overflow-select')).not.toBeInTheDocument()
  })

  it('renders mode + max-concurrent only when mode=Restart', () => {
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Restart', maxConcurrentRuns: 1 })}
        onChange={vi.fn()}
      />,
    )

    expect(screen.getByTestId('concurrency-mode-select')).toBeInTheDocument()
    expect(screen.getByTestId('concurrency-max-concurrent-input')).toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-max-queued-input')).not.toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-overflow-select')).not.toBeInTheDocument()
  })

  it('renders all four controls when mode=Queued', () => {
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Queued', maxConcurrentRuns: 1, maxQueuedRuns: 5 })}
        onChange={vi.fn()}
      />,
    )

    expect(screen.getByTestId('concurrency-mode-select')).toBeInTheDocument()
    expect(screen.getByTestId('concurrency-max-concurrent-input')).toBeInTheDocument()
    expect(screen.getByTestId('concurrency-max-queued-input')).toBeInTheDocument()
    expect(screen.getByTestId('concurrency-overflow-select')).toBeInTheDocument()
  })

  it('renders mode + max-concurrent + overflow when mode=Parallel', () => {
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Parallel', maxConcurrentRuns: 3 })}
        onChange={vi.fn()}
      />,
    )

    expect(screen.getByTestId('concurrency-mode-select')).toBeInTheDocument()
    expect(screen.getByTestId('concurrency-max-concurrent-input')).toBeInTheDocument()
    expect(screen.queryByTestId('concurrency-max-queued-input')).not.toBeInTheDocument()
    expect(screen.getByTestId('concurrency-overflow-select')).toBeInTheDocument()
  })

  it('pins maxConcurrentRuns to 1 when switching to Single', () => {
    const onChange = vi.fn()
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Parallel', maxConcurrentRuns: 5 })}
        onChange={onChange}
      />,
    )

    const select = screen.getByLabelText(/Mode/i)
    fireEvent.mouseDown(select)
    const listbox = within(screen.getByRole('listbox'))
    fireEvent.click(listbox.getByText('Single'))

    expect(onChange).toHaveBeenCalledWith(
      expect.objectContaining({ mode: 'Single', maxConcurrentRuns: 1 }),
    )
  })

  it('emits onChange with parsed maxConcurrentRuns', () => {
    const onChange = vi.fn()
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Parallel', maxConcurrentRuns: 1 })}
        onChange={onChange}
      />,
    )

    const input = screen.getByTestId('concurrency-max-concurrent-input') as HTMLInputElement
    fireEvent.change(input, { target: { value: '4' } })

    expect(onChange).toHaveBeenCalledWith(
      expect.objectContaining({ maxConcurrentRuns: 4 }),
    )
  })

  it('emits onChange with parsed maxQueuedRuns', () => {
    const onChange = vi.fn()
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Queued', maxQueuedRuns: 0 })}
        onChange={onChange}
      />,
    )

    const input = screen.getByTestId('concurrency-max-queued-input') as HTMLInputElement
    fireEvent.change(input, { target: { value: '7' } })

    expect(onChange).toHaveBeenCalledWith(
      expect.objectContaining({ maxQueuedRuns: 7 }),
    )
  })

  it('ignores invalid (negative) maxConcurrentRuns input', () => {
    const onChange = vi.fn()
    render(
      <ConcurrencySection
        value={makeValue({ mode: 'Parallel', maxConcurrentRuns: 2 })}
        onChange={onChange}
      />,
    )

    const input = screen.getByTestId('concurrency-max-concurrent-input') as HTMLInputElement
    fireEvent.change(input, { target: { value: '0' } })

    expect(onChange).not.toHaveBeenCalled()
  })
})
