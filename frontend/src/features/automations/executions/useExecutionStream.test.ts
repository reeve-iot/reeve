import { renderHook, act } from '@testing-library/react'
import { vi, describe, it, expect, beforeEach, afterEach } from 'vitest'
import { useExecutionStream } from './useExecutionStream'

type MockConn = {
  on: ReturnType<typeof vi.fn>
  start: ReturnType<typeof vi.fn>
  stop: ReturnType<typeof vi.fn>
  invoke: ReturnType<typeof vi.fn>
  onreconnecting: ReturnType<typeof vi.fn>
  onreconnected: ReturnType<typeof vi.fn>
  onclose: ReturnType<typeof vi.fn>
  state: string
  connectionId: null
}

function getLastConn(): MockConn {
  return (globalThis as Record<string, unknown>).__lastSignalRConn as MockConn
}

describe('useExecutionStream', () => {
  beforeEach(() => {
    ;(globalThis as Record<string, unknown>).__lastSignalRConn = undefined
  })

  it('connects to hub and subscribes to events when enabled', async () => {
    const { unmount } = renderHook(() => useExecutionStream('wf-123', 'ex-1', true))

    await act(async () => {
      await Promise.resolve()
      await Promise.resolve()
      await Promise.resolve()
    })

    const conn = getLastConn()
    expect(conn).toBeDefined()
    expect(conn.start).toHaveBeenCalled()
    expect(conn.invoke).toHaveBeenCalledWith('JoinWorkflow', 'wf-123')
    expect(conn.on).toHaveBeenCalledWith('NodeStarted', expect.any(Function))
    expect(conn.on).toHaveBeenCalledWith('NodeCompleted', expect.any(Function))
    expect(conn.on).toHaveBeenCalledWith('NodeFailed', expect.any(Function))

    unmount()
    expect(conn.stop).toHaveBeenCalled()
  })

  it('updates highlights based on events', async () => {
    const { result } = renderHook(() => useExecutionStream('wf-123', 'ex-1', true))

    await act(async () => {
      await Promise.resolve()
      await Promise.resolve()
      await Promise.resolve()
    })

    const conn = getLastConn()
    expect(conn).toBeDefined()

    const onCalls = vi.mocked(conn.on).mock.calls
    const onNodeStarted = onCalls.find(call => call[0] === 'NodeStarted')![1] as (...args: unknown[]) => void
    const onNodeCompleted = onCalls.find(call => call[0] === 'NodeCompleted')![1] as (...args: unknown[]) => void
    const onNodeFailed = onCalls.find(call => call[0] === 'NodeFailed')![1] as (...args: unknown[]) => void

    act(() => {
      onNodeStarted({ executionId: 'ex-1', nodeId: 'n1', inputs: { a: 1 } })
    })

    expect(result.current.highlights).toEqual([
      { nodeId: 'n1', status: 'running', inputsJson: '{\n  "a": 1\n}' }
    ])

    act(() => {
      onNodeCompleted({ executionId: 'ex-1', nodeId: 'n1', inputs: { a: 1 }, outputs: { b: 2 }, durationMs: 100 })
    })

    expect(result.current.highlights).toEqual([
      { nodeId: 'n1', status: 'success', inputsJson: '{\n  "a": 1\n}', outputsJson: '{\n  "b": 2\n}' }
    ])

    act(() => {
      onNodeFailed({ executionId: 'ex-1', nodeId: 'n2', inputs: { x: 9 }, error: 'failed', durationMs: 50 })
    })

    expect(result.current.highlights).toEqual([
      { nodeId: 'n1', status: 'success', inputsJson: '{\n  "a": 1\n}', outputsJson: '{\n  "b": 2\n}' },
      { nodeId: 'n2', status: 'error', inputsJson: '{\n  "x": 9\n}' }
    ])
  })

  it('shows only the opened execution and drops its blocks when another is opened', async () => {
    const { result, rerender } = renderHook(({ id }) => useExecutionStream('wf-123', id, true), {
      initialProps: { id: 'ex-1' },
    })

    await act(async () => {
      for (let i = 0; i < 5; i += 1) await Promise.resolve()
    })
    const started = vi.mocked(getLastConn().on).mock.calls.find((call) => call[0] === 'NodeStarted')![1] as (
      event: unknown,
    ) => void

    act(() => {
      started({ executionId: 'ex-1', nodeId: 'mine', inputs: null })
      started({ executionId: 'ex-2', nodeId: 'theirs', inputs: null })
    })
    expect(result.current.highlights.map((highlight) => highlight.nodeId)).toEqual(['mine'])

    rerender({ id: 'ex-2' })
    expect(result.current.highlights).toEqual([])
  })

  describe('when the cluster refuses the join', () => {
    beforeEach(() => {
      vi.useFakeTimers()
    })

    afterEach(() => {
      vi.useRealTimers()
    })

    async function settle() {
      await act(async () => {
        for (let i = 0; i < 5; i += 1) await Promise.resolve()
      })
    }

    it('stops the connection and reconnects through the restart loop, joining the workflow again', async () => {
      const { unmount } = renderHook(() => useExecutionStream('wf-123', 'ex-1', true))
      await settle()
      const conn = getLastConn()
      expect(conn.start).toHaveBeenCalledTimes(1)

      conn.invoke.mockRejectedValueOnce(new Error("An unexpected error occurred invoking 'JoinWorkflow' on the server. HubException: replica_fenced"))
      const reconnected = conn.onreconnected.mock.calls[0]![0] as () => void
      reconnected()
      await settle()
      expect(conn.stop).toHaveBeenCalledTimes(1)

      const closed = conn.onclose.mock.calls[0]![0] as () => void
      closed()
      await act(async () => { await vi.advanceTimersByTimeAsync(6_000) })
      await settle()

      expect(conn.start).toHaveBeenCalledTimes(2)
      expect(conn.invoke.mock.calls.filter((call) => call[0] === 'JoinWorkflow')).toHaveLength(3)
      unmount()
    })

    it('keeps a connection up when the join fails for any other reason', async () => {
      const { unmount } = renderHook(() => useExecutionStream('wf-123', 'ex-1', true))
      await settle()
      const conn = getLastConn()

      conn.invoke.mockRejectedValueOnce(new Error('Workflow not found'))
      const reconnected = conn.onreconnected.mock.calls[0]![0] as () => void
      reconnected()
      await settle()

      expect(conn.stop).not.toHaveBeenCalled()
      unmount()
    })

    it('restarts a connection the automatic policy gave up on, and stops restarting once unmounted', async () => {
      const { unmount } = renderHook(() => useExecutionStream('wf-123', 'ex-1', true))
      await settle()
      const conn = getLastConn()
      const closed = conn.onclose.mock.calls[0]![0] as () => void

      closed()
      await act(async () => { await vi.advanceTimersByTimeAsync(6_000) })
      expect(conn.start).toHaveBeenCalledTimes(2)

      closed()
      unmount()
      await act(async () => { await vi.advanceTimersByTimeAsync(60_000) })
      expect(conn.start).toHaveBeenCalledTimes(2)
    })
  })
})
