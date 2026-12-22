import React from 'react'
import { QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { render as renderWithProviders } from '../../test/render'
import type { UserPreferencesResponse } from '../../contracts/generated/dashboards'
import { VIEW_MODE_STORAGE_KEY } from '../viewMode/viewMode'
import { resetViewModeStore, useViewModeStore, viewModeGuards } from '../viewMode/viewModeStore'
import { AuthBootstrap } from './AuthBootstrap'
import { useAuthStore } from './authStore'
import { RequireAuth } from './RequireAuth'

function createMemoryStorage(): Storage {
  const map = new Map<string, string>()
  return {
    get length() {
      return map.size
    },
    clear: () => map.clear(),
    getItem: (key: string) => (map.has(key) ? (map.get(key) as string) : null),
    key: (index: number) => Array.from(map.keys())[index] ?? null,
    removeItem: (key: string) => {
      map.delete(key)
    },
    setItem: (key: string, value: string) => {
      map.set(key, value)
    },
  }
}

function renderBootstrap() {
  return render(
    React.createElement(QueryClientProvider, { client: queryClient }, React.createElement(AuthBootstrap)),
  )
}

function renderBootstrapUnderGuard() {
  return renderWithProviders(
    <>
      <AuthBootstrap />
      <Routes>
        <Route element={<RequireAuth />}>
          <Route path="/" element={<p>The page that was asked for</p>} />
        </Route>
        <Route path="/login" element={<p>Sign in to Reeve</p>} />
      </Routes>
    </>,
  )
}

async function settle(ms = 1) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms)
  })
}

const prefs = (customProperties: Record<string, unknown>): UserPreferencesResponse => ({
  favoriteDeviceIds: [],
  customProperties,
})

function seedViewModeSession() {
  useViewModeStore.getState().setMode('advanced')
  viewModeGuards.hasReconciled = true
  viewModeGuards.userInteracted = true
  viewModeGuards.hasDeferredWrite = true
  queryClient.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'advanced' }))
}

describe('AuthBootstrap', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetViewModeStore()
    queryClient.clear()
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  afterEach(() => {
    vi.useRealTimers()
    cleanup()
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
    resetViewModeStore()
  })

  it('tears the whole session down — not just the auth store — when `auth.me` answers 401 with a principal in the store', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new ApiError('Unauthenticated', 401))
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    seedViewModeSession()
    useAuthStore.setState({ status: 'unknown' })
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')

    renderBootstrap()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('anonymous'))
    expect(viewModeGuards).toEqual({
      hasReconciled: false,
      userInteracted: false,
      hasDeferredWrite: false,
    })
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()
    expect(useViewModeStore.getState().mode).toBe('basic')
    expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
  })

  it('resolves the session to anonymous so the route guards stop showing the bootstrap spinner', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new ApiError('Unauthenticated', 401))

    renderBootstrap()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('anonymous'))
    expect(useAuthStore.getState().user).toBeNull()
  })

  it('keeps the per-device view-mode cache on a 401 at start, because no session had started', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new ApiError('Unauthenticated', 401))
    seedViewModeSession()
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')

    renderBootstrap()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('anonymous'))
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(useViewModeStore.getState().mode).toBe('advanced')
  })

  it('leaves the view-mode session intact when `auth.me` resolves', async () => {
    vi.spyOn(apiClient.auth, 'me').mockResolvedValue(buildUser())
    seedViewModeSession()

    renderBootstrap()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('authenticated'))
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(useViewModeStore.getState().mode).toBe('advanced')
    expect(viewModeGuards.hasReconciled).toBe(true)
  })

  it.each([
    ['a network error', new ApiError('Network Error')],
    ['a timeout', new ApiError('timeout of 10000ms exceeded')],
    ['a 500', new ApiError('Internal Server Error', 500)],
    ['a 502 of the balancer', new ApiError('Bad Gateway', 502)],
    ['a 503', new ApiError('The database is not answering. Try again in a moment.', 503, 'database_unavailable')],
    ['a 504 of the balancer', new ApiError('Gateway Timeout', 504)],
  ])('waits on %s at start and then opens the page that was asked for, without a sign-in', async (_, failure) => {
    vi.useFakeTimers()
    const me = vi.spyOn(apiClient.auth, 'me').mockRejectedValue(failure)
    seedViewModeSession()

    renderBootstrapUnderGuard()
    await settle()

    for (let round = 0; round < 24; round += 1) {
      expect(screen.getByRole('heading', { name: 'Reeve is not answering.' })).toBeInTheDocument()
      await settle(6_000)
    }
    expect(me.mock.calls.length).toBeGreaterThanOrEqual(24)
    expect(useAuthStore.getState().status).toBe('unknown')
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')

    me.mockResolvedValue(buildUser(['devices.view']))
    await settle(6_000)

    expect(screen.getByText('The page that was asked for')).toBeInTheDocument()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
  })

  it('asks again at once when the browser is back online', async () => {
    vi.useFakeTimers()
    const me = vi.spyOn(apiClient.auth, 'me').mockRejectedValueOnce(new ApiError('Network Error'))
    me.mockResolvedValue(buildUser(['devices.view']))

    renderBootstrapUnderGuard()
    await settle()
    expect(me).toHaveBeenCalledTimes(1)

    await act(async () => {
      window.dispatchEvent(new Event('online'))
      await vi.advanceTimersByTimeAsync(1)
    })

    expect(me).toHaveBeenCalledTimes(2)
    expect(screen.getByText('The page that was asked for')).toBeInTheDocument()
  })

  it('goes to the sign-in when the answer after the wait is a 401', async () => {
    vi.useFakeTimers()
    const me = vi.spyOn(apiClient.auth, 'me').mockRejectedValueOnce(new ApiError('Bad Gateway', 502))
    me.mockRejectedValue(new ApiError('Unauthenticated', 401))

    renderBootstrapUnderGuard()
    await settle()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
    await settle(6_000)

    expect(screen.getByText('Sign in to Reeve')).toBeInTheDocument()
    await settle(60_000)
    expect(me).toHaveBeenCalledTimes(2)
  })

  it('offers the way to the sign-in while it waits, and stops asking once it is taken', async () => {
    vi.useFakeTimers()
    const me = vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new ApiError('Network Error'))

    renderBootstrapUnderGuard()
    await settle()
    fireEvent.click(screen.getByRole('link', { name: 'Go to sign-in' }))
    await settle(60_000)

    expect(screen.getByText('Sign in to Reeve')).toBeInTheDocument()
    expect(me).toHaveBeenCalledTimes(1)
  })
})
