import { act, screen } from '@testing-library/react'
import { Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { signInWith } from '../../../test/widgetWatch'
import { render } from '../../../test/render'
import { resetAuthStore, useAuthStore } from '../../auth/authStore'
import { RequireAuth } from '../../auth/RequireAuth'
import type { Question } from '../contract/questions'
import { useQuestion } from './useQuestion'

const usage: Question = {
  kind: 'usage',
  fromUtc: '2026-05-01T00:00:00Z',
  toUtc: '2026-05-31T23:59:59Z',
  utilityTypes: ['Electricity'],
  meterIds: null,
  tariffPlanId: null,
  granularity: 'Day',
  groupBy: 'UtilityType',
  includeFixedCosts: false,
}

function Usage() {
  const { data } = useQuestion(usage)
  return <p>{data ? 'answered' : 'asking'}</p>
}

const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))

describe('useQuestion while the usage history is pending', () => {
  let get: ReturnType<typeof vi.spyOn>

  beforeEach(() => {
    vi.useFakeTimers()
    get = vi.spyOn(apiClient.utility.aggregation, 'get').mockResolvedValue({ rows: [], historyPending: true } as never)
  })

  afterEach(() => {
    vi.useRealTimers()
    vi.restoreAllMocks()
    resetAuthStore()
  })

  it('repeats the question once for all who ask it, and not at all when nobody does', async () => {
    const { unmount } = render(
      <>
        <Usage />
        <Usage />
      </>,
    )
    await pass(0)
    expect(screen.getAllByText('answered')).toHaveLength(2)
    expect(get).toHaveBeenCalledTimes(1)

    await pass(5_000)
    await pass(5_000)
    expect(get).toHaveBeenCalledTimes(3)

    unmount()
    await pass(30_000)
    expect(get).toHaveBeenCalledTimes(3)
  })

  it('does not repeat the question after sign-out', async () => {
    signInWith()
    render(
      <Routes>
        <Route element={<RequireAuth />}>
          <Route path="/" element={<Usage />} />
        </Route>
        <Route path="/login" element={<p>signed out</p>} />
      </Routes>,
    )
    await pass(5_000)
    expect(get).toHaveBeenCalledTimes(2)

    act(() => useAuthStore.getState().clearSession())
    expect(screen.getByText('signed out')).toBeInTheDocument()
    await pass(120_000)
    expect(get).toHaveBeenCalledTimes(2)
  })
})
