import React from 'react'
import { QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { Route, Routes } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { ApiError, PROVIDER_UNAVAILABLE_RETRY_DELAY_MS } from '../../lib/http'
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
        <Route path="/" element={<RequireAuth />} />
        <Route path="/login" element={<p>Sign in to Reeve</p>} />
      </Routes>
    </>,
  )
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

  it('tears the whole session down — not just the auth store — when `auth.me` fails with a principal in the store', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new Error('Internal Server Error'))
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
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new Error('Internal Server Error'))

    renderBootstrap()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('anonymous'))
    expect(useAuthStore.getState().user).toBeNull()
  })

  it('keeps the per-device view-mode cache on a failed bootstrap — no session had started', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(new Error('Internal Server Error'))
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

  it('holds the guards on the spinner, never the sign-in page, when the provider that refreshes the session is unreachable', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(
      new ApiError('OIDC session refresh is unavailable.', 503),
    )
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    seedViewModeSession()
    useAuthStore.setState({ status: 'unknown' })

    renderBootstrapUnderGuard()

    await waitFor(() => expect(apiClient.auth.me).toHaveBeenCalled())
    expect(useAuthStore.getState().status).toBe('unknown')
    expect(screen.getByText('Loading Reeve')).toBeInTheDocument()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()

    expect(useAuthStore.getState().user).not.toBeNull()
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(viewModeGuards.hasReconciled).toBe(true)
  })

  it('holds the guards on the spinner when the replica itself refused at admission, which says nothing about the session', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(
      new ApiError('This server is not ready to handle the request.', 503, 'replica_not_serving'),
    )
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    useAuthStore.setState({ status: 'unknown' })

    renderBootstrapUnderGuard()

    await waitFor(() => expect(apiClient.auth.me).toHaveBeenCalled())
    expect(useAuthStore.getState().status).toBe('unknown')
    expect(screen.getByText('Loading Reeve')).toBeInTheDocument()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
  })

  it('holds the session when the outage outlasts the retry budget, rather than ending it on the settled 503', async () => {
    vi.useFakeTimers()
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(
      new ApiError('OIDC session refresh is unavailable.', 503),
    )
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    seedViewModeSession()
    useAuthStore.setState({ status: 'unknown' })

    renderBootstrapUnderGuard()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    for (let retry = 0; retry < 3; retry += 1) {
      await act(async () => {
        await vi.advanceTimersByTimeAsync(PROVIDER_UNAVAILABLE_RETRY_DELAY_MS)
      })
    }
    expect(queryClient.getQueryState(queryKeys.auth.me)?.status).toBe('error')

    await act(async () => {
      await vi.advanceTimersByTimeAsync(1)
    })

    expect(useAuthStore.getState().status).toBe('unknown')
    expect(screen.getByText('Loading Reeve')).toBeInTheDocument()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
    expect(useAuthStore.getState().user).not.toBeNull()
    expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    expect(viewModeGuards.hasReconciled).toBe(true)
  })

  it('keeps retrying a provider outage instead of failing the gate', async () => {
    vi.spyOn(apiClient.auth, 'me').mockRejectedValue(
      new ApiError('OIDC session refresh is unavailable.', 503),
    )

    renderBootstrap()

    await waitFor(() => expect(apiClient.auth.me).toHaveBeenCalledTimes(1))
    expect(queryClient.getQueryState(queryKeys.auth.me)?.status).toBe('pending')
    expect(useAuthStore.getState().status).toBe('unknown')
  })

  it('lands signed in on the probe that follows a provider outage, without ever showing the sign-in page', async () => {
    vi.useFakeTimers()
    const me = vi
      .spyOn(apiClient.auth, 'me')
      .mockRejectedValueOnce(new ApiError('OIDC session refresh is unavailable.', 503))
      .mockResolvedValue(buildUser(['devices.view']))
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
    seedViewModeSession()
    useAuthStore.setState({ status: 'unknown' })

    renderBootstrapUnderGuard()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    expect(useAuthStore.getState().status).toBe('unknown')
    expect(screen.getByText('Loading Reeve')).toBeInTheDocument()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
    expect(useAuthStore.getState().user).not.toBeNull()
    expect(viewModeGuards.hasReconciled).toBe(true)

    await act(async () => {
      await vi.advanceTimersByTimeAsync(PROVIDER_UNAVAILABLE_RETRY_DELAY_MS)
      await vi.advanceTimersByTimeAsync(1)
    })

    expect(me.mock.calls.length).toBeGreaterThanOrEqual(2, 'the probe must actually be made again')
    expect(useAuthStore.getState().status).toBe('authenticated')
    expect(useAuthStore.getState().user).not.toBeNull()
    expect(screen.queryByText('Sign in to Reeve')).not.toBeInTheDocument()
  })
})
