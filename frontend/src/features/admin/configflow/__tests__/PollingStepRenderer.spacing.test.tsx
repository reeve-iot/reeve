import { act, render } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { useState } from 'react'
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

describe('PollingStepRenderer (spacing)', () => {
  afterEach(() => {
    vi.useRealTimers()
  })

  it('fires exactly 4 submit calls for Poll×3 + Finish with spacing ≥ intervalMs', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const callTimes: number[] = []
    const onPoll = vi.fn(() => {
      callTimes.push(Date.now())
    })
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

    for (let i = 0; i < 4; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }

    expect(onPoll).toHaveBeenCalledTimes(4)
    for (let i = 1; i < callTimes.length; i++) {
      const delta = callTimes[i] - callTimes[i - 1]
      expect(delta).toBeGreaterThanOrEqual(intervalMs)
    }

    unmount()

    act(() => {
      vi.advanceTimersByTime(intervalMs * 5)
    })
    expect(onPoll).toHaveBeenCalledTimes(4)
  })

  it('in-flight guard holds — exactly one onPoll across many intervals when submit never resolves', () => {
    vi.useFakeTimers()
    const intervalMs = 800
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    function Harness() {
      const [pending, setPending] = useState(false)
      return (
        <PollingStepRenderer
          step={step}
          serverIntervalMs={intervalMs}
          isPending={pending}
          onPoll={(answers) => {
            onPoll(answers)
            setPending(true)
          }}
          onCancel={() => {}}
        />
      )
    }

    renderWithTheme(<Harness />)

    for (let i = 0; i < 20; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }

    expect(onPoll).toHaveBeenCalledTimes(1)
  })

  it('Spacing invariant holds with synchronous parent updates', () => {
    vi.useFakeTimers()
    const intervalMs = 600
    const callTimes: number[] = []

    function Harness() {
      const [tick, setTick] = useState(0)
      return (
        <PollingStepRenderer
          step={buildStep({ pollIntervalMs: intervalMs, id: `polling-${tick}` })}
          serverIntervalMs={intervalMs}
          isPending={false}
          onPoll={() => {
            callTimes.push(Date.now())
            setTick((t) => t + 1)
          }}
          onCancel={() => {}}
        />
      )
    }

    renderWithTheme(<Harness />)

    for (let i = 0; i < 10; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }

    expect(callTimes).toHaveLength(10)
    for (let i = 1; i < callTimes.length; i++) {
      const delta = callTimes[i] - callTimes[i - 1]
      expect(delta).toBeGreaterThanOrEqual(intervalMs)
    }
  })

  it('honours intervalMs changes in both directions (shorter then longer)', () => {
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
          serverIntervalMs={250}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )
    act(() => {
      vi.advanceTimersByTime(250)
    })
    expect(onPoll).toHaveBeenCalledTimes(2)

    rerender(
      <ThemeProvider theme={theme}>
        <PollingStepRenderer
          step={step}
          serverIntervalMs={1500}
          isPending={false}
          onPoll={onPoll}
          onCancel={() => {}}
        />
      </ThemeProvider>,
    )

    act(() => {
      vi.advanceTimersByTime(1000)
    })
    expect(onPoll).toHaveBeenCalledTimes(2)

    act(() => {
      vi.advanceTimersByTime(500)
    })
    expect(onPoll).toHaveBeenCalledTimes(3)
  })

  it('cleans up the armed timer when unmounted mid-cycle', () => {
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

    for (let i = 0; i < 3; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }
    expect(onPoll).toHaveBeenCalledTimes(3)

    act(() => {
      vi.advanceTimersByTime(intervalMs / 2)
    })
    expect(onPoll).toHaveBeenCalledTimes(3)

    unmount()

    act(() => {
      vi.advanceTimersByTime(intervalMs * 10)
    })
    expect(onPoll).toHaveBeenCalledTimes(3)
  })

  it('stable serverIntervalMs does NOT stop polling after first tick', () => {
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

    for (let i = 0; i < 8; i++) {
      act(() => {
        vi.advanceTimersByTime(intervalMs)
      })
    }

    expect(onPoll).toHaveBeenCalledTimes(8)
  })

  it('nonce bumps on skipped ticks: polling resumes immediately after isPending=false', () => {
    vi.useFakeTimers()
    const intervalMs = 1000
    const onPoll = vi.fn()
    const step = buildStep({ pollIntervalMs: intervalMs })

    const { rerender } = renderWithTheme(
      <PollingStepRenderer
        step={step}
        serverIntervalMs={intervalMs}
        isPending={true}
        onPoll={onPoll}
        onCancel={() => {}}
      />,
    )

    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(0)

    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(0)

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
    expect(onPoll).toHaveBeenCalledTimes(1)

    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    act(() => {
      vi.advanceTimersByTime(intervalMs)
    })
    expect(onPoll).toHaveBeenCalledTimes(3)
  })
})
