import { act, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { Timestamp } from './Timestamp'

const NOW = new Date('2026-10-27T12:00:00Z')

describe('Timestamp', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    vi.setSystemTime(NOW)
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('stays current without a re-render of its parent', () => {
    let parentRenders = 0
    function Parent() {
      parentRenders += 1
      return <p data-testid="t"><Timestamp value={NOW.toISOString()} /></p>
    }
    render(<Parent />)
    expect(screen.getByTestId('t')).toHaveTextContent('just now')

    act(() => {
      vi.advanceTimersByTime(5 * 60_000)
    })

    expect(screen.getByTestId('t')).toHaveTextContent('5 min ago')
    expect(parentRenders).toBe(1)
  })

  it('shares one timer between rows and stops it when the last one unmounts', () => {
    const { unmount } = render(
      <>
        <Timestamp value={NOW.toISOString()} />
        <Timestamp value={NOW.toISOString()} />
      </>,
    )
    expect(vi.getTimerCount()).toBe(1)
    unmount()
    expect(vi.getTimerCount()).toBe(0)
  })

  it('refreshes when a hidden tab becomes visible again', () => {
    render(<p data-testid="t"><Timestamp value={NOW.toISOString()} /></p>)
    vi.setSystemTime(new Date(NOW.getTime() + 5 * 60_000))
    expect(screen.getByTestId('t')).toHaveTextContent('just now')

    act(() => {
      document.dispatchEvent(new Event('visibilitychange'))
    })

    expect(screen.getByTestId('t')).toHaveTextContent('5 min ago')
  })

  it('keeps the exact instant reachable behind a relative text', () => {
    render(<Timestamp value={new Date(NOW.getTime() - 5 * 60_000).toISOString()} />)
    const element = screen.getByText('5 min ago')
    expect(element.tagName).toBe('TIME')
    expect(element).toHaveAttribute('dateTime', '2026-10-27T11:55:00.000Z')
    expect(element.getAttribute('title')).toMatch(/^Oct 27, 2026, \d{2}:55:00$/)
  })

  it('shows the fallback for a missing value', () => {
    render(<p data-testid="t"><Timestamp value={null} fallback="never" /></p>)
    expect(screen.getByTestId('t')).toHaveTextContent('never')
  })
})
