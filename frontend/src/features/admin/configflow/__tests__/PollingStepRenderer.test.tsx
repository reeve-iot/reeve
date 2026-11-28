import { act, render } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { PollingStepRenderer } from '../PollingStepRenderer'
import { theme } from '../../../../lib/theme'
import type { ConfigFlowStep } from '../../../../contracts/generated/configFlow'

function buildStep(overrides: Partial<ConfigFlowStep> = {}): ConfigFlowStep {
  return {
    id: 'polling-step',
    title: 'Waiting',
    description: 'Press the device button…',
    mode: 'Polling',
    allowBack: false,
    pollIntervalMs: 1000,
    ...overrides,
  }
}

function renderWithTheme(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

describe('PollingStepRenderer (re-arm)', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('fires onPoll exactly N times when the server returns Poll N-1 times then NextStep', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    const callTimes: number[] = []
    onPoll.mockImplementation(() => {
      callTimes.push(Date.now())
    })

    const { rerender, unmount } = renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(1)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={intervalMs}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )
    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(2)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={intervalMs}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )
    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(3)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={intervalMs}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )
    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(4)

    unmount()

    act(() => {
      vi.advanceTimersByTime(intervalMs * 2)
    })
    expect(onPoll).toHaveBeenCalledTimes(4)

    for (let i = 1; i < callTimes.length; i++) {
      expect(callTimes[i] - callTimes[i - 1]).toBeGreaterThanOrEqual(intervalMs)
    }
  })

  it('keeps polling across 6× intervalMs window with stable serverIntervalMs', () => {
    vi.useFakeTimers()
    const intervalMs = 500
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    for (let i = 0; i < 6; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }

    expect(onPoll).toHaveBeenCalledTimes(6)
  })

  it('fires exactly one onPoll across 5× intervalMs when the submit never resolves (in-flight guard holds)', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const step = buildStep({ pollIntervalMs: intervalMs })

    const onPoll = vi.fn()

    const { rerender } = renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(1)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={intervalMs}
          isPending={true}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )

    act(() => {
      vi.advanceTimersByTime(intervalMs * 5)
    })
    expect(onPoll).toHaveBeenCalledTimes(1)
  })

  it('respects intervalMs spacing: no call before the first interval elapses', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    act(() => {
      vi.advanceTimersByTime(intervalMs - 1)
    })
    expect(onPoll).not.toHaveBeenCalled()

    act(() => {
      vi.advanceTimersByTime(1)
    })
    expect(onPoll).toHaveBeenCalledTimes(1)
  })

  it('cleans up the timer on unmount', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    const { unmount } = renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    unmount()

    act(() => {
      vi.advanceTimersByTime(intervalMs * 3)
    })

    expect(onPoll).not.toHaveBeenCalled()
  })

  it('arms a new timer when serverIntervalMs changes mid-flow', () => {
    vi.useFakeTimers()
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: 1000 })

    const { rerender } = renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={1000}
        isPending={false}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    act(() => {
      vi.advanceTimersByTime(1000)
    })
    expect(onPoll).toHaveBeenCalledTimes(1)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={500}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )

    act(() => {
      vi.advanceTimersByTime(500)
    })
    expect(onPoll).toHaveBeenCalledTimes(2)
  })
})
