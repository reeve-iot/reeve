import React from 'react'
import { QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, renderHook, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { z } from 'zod'

import { apiClient } from '../../lib/api'
import { apiRequest } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import type { UserPreferencesResponse } from '../../contracts/generated/dashboards'
import type { NavigationGroup, NavigationItem } from '../layout/pluginNav'
import { useViewMode } from '../viewMode/useViewMode'
import { VIEW_MODE_STORAGE_KEY } from '../viewMode/viewMode'
import { resetViewModeStore, useViewModeStore, viewModeGuards } from '../viewMode/viewModeStore'
import { useAuthStore } from './authStore'
import { BINDING_VERIFIER_STORAGE_KEY, mintBindingVerifier, readBindingVerifier } from './challengeBinding'
import { endSession } from './endSession'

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

function Wrapper({ children }: { children: React.ReactNode }) {
  return React.createElement(QueryClientProvider, { client: queryClient }, children)
}

const prefs = (customProperties: Record<string, unknown>): UserPreferencesResponse => ({
  favoriteDeviceIds: [],
  customProperties,
})

const item = (to: string, label: string, extra: Partial<NavigationItem> = {}): NavigationItem => ({
  to,
  label,
  icon: null,
  ...extra,
})

const dashboardItem: NavigationItem = item('/app/dashboard', 'Dashboard', {
  requiredPermissions: ['rooms.view', 'devices.view'],
})

const navGroups: NavigationGroup[] = [
  { label: 'Home', items: [item('/app/devices', 'Devices', { requiredPermissions: ['devices.view'] })] },
  {
    label: 'System',
    items: [
      item('/app/admin/plugins', 'Integrations', {
        basicHidden: true,
        advancedOnly: true,
        requiredPermissions: ['integrations.manage'],
      }),
    ],
  },
]

function signIn() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'integrations.manage']))
}

function signInAsOtherPrincipal() {
  useAuthStore.getState().setAuthenticated({
    ...buildUser(['devices.view', 'integrations.manage']),
    id: '11111111-1111-4111-8111-111111111111',
  })
}

function renderViewMode() {
  return renderHook(() => useViewMode({ navGroups, dashboardItem }), { wrapper: Wrapper })
}

describe('endSession', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetViewModeStore()
    queryClient.clear()
  })

  afterEach(() => {
    cleanup()
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
    resetViewModeStore()
  })

  describe('teardown', () => {
    it('re-arms the view-mode store, its guards, the mode cache and the preferences baseline', () => {
      signIn()
      useViewModeStore.getState().setMode('advanced')
      viewModeGuards.hasReconciled = true
      viewModeGuards.userInteracted = true
      viewModeGuards.hasDeferredWrite = true
      queryClient.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'advanced' }))
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')

      endSession()

      expect(useAuthStore.getState().status).toBe('anonymous')
      expect(useAuthStore.getState().user).toBeNull()
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()
      expect(useViewModeStore.getState().mode).toBe('basic')
      expect(viewModeGuards).toEqual({
        hasReconciled: false,
        userInteracted: false,
        hasDeferredWrite: false,
      })
      expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
    })

    it('clears the 2FA binding verifier', () => {
      signIn()
      mintBindingVerifier()
      expect(readBindingVerifier()).not.toBeUndefined()

      endSession()

      expect(readBindingVerifier()).toBeUndefined()
      expect(storage.getItem(BINDING_VERIFIER_STORAGE_KEY)).toBeNull()
    })

    it('is a no-op once the session is already anonymous', () => {
      signIn()
      endSession()

      useViewModeStore.getState().setMode('advanced')
      viewModeGuards.hasReconciled = true

      endSession()

      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(viewModeGuards.hasReconciled).toBe(true)
    })

    it('leaves the view-mode session intact on a cold boot, before any sign-in', () => {
      expect(useAuthStore.getState().status).toBe('unknown')
      expect(useAuthStore.getState().user).toBeNull()

      storage.setItem(VIEW_MODE_STORAGE_KEY, 'advanced')
      resetViewModeStore()
      expect(useViewModeStore.getState().mode).toBe('advanced')

      endSession()

      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(useAuthStore.getState().status).toBe('anonymous')
    })

    it("tears down from 'pending-password-change', where `user` is null", () => {
      signIn()
      useAuthStore.getState().setPendingPasswordChange()
      useViewModeStore.getState().setMode('advanced')
      viewModeGuards.hasReconciled = true
      viewModeGuards.hasDeferredWrite = true
      queryClient.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'advanced' }))
      expect(useAuthStore.getState().user).toBeNull()

      endSession()

      expect(useAuthStore.getState().status).toBe('anonymous')
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()
      expect(useViewModeStore.getState().mode).toBe('basic')
      expect(viewModeGuards.hasReconciled).toBe(false)
      expect(viewModeGuards.hasDeferredWrite).toBe(false)
      expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
    })
  })

  describe('next session after a logout in the same tab', () => {
    it("reconciles to the NEXT user's own server viewMode", async () => {
      const readSpy = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'basic' }))
      signIn()
      const sessionA = renderViewMode()
      await waitFor(() => expect(viewModeGuards.hasReconciled).toBe(true))
      expect(readSpy).toHaveBeenCalled()
      sessionA.unmount()

      endSession()

      readSpy.mockResolvedValue(prefs({ viewMode: 'advanced' }))
      signIn()
      const sessionB = renderViewMode()

      await waitFor(() => expect(sessionB.result.current.mode).toBe('advanced'))
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it("does not flush the previous user's deferred write into the next account", async () => {
      const readSpy = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'basic', onboarding: { checklistDismissed: true } }))
      const writeSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('offline'))
      signIn()
      const sessionA = renderViewMode()
      await waitFor(() => expect(readSpy).toHaveBeenCalled())
      await act(async () => {
        await sessionA.result.current.setMode('advanced')
      })
      expect(writeSpy).toHaveBeenCalledTimes(1)
      expect(viewModeGuards.hasDeferredWrite).toBe(true)
      expect(useViewModeStore.getState().mode).toBe('advanced')
      sessionA.unmount()

      endSession()

      readSpy.mockResolvedValue(prefs({ viewMode: 'basic' }))
      writeSpy.mockResolvedValue(prefs({ viewMode: 'basic' }))
      writeSpy.mockClear()
      signIn()
      const sessionB = renderViewMode()

      await waitFor(() => expect(sessionB.result.current.mode).toBe('basic'))
      await act(async () => {
        await Promise.resolve()
      })
      expect(writeSpy).not.toHaveBeenCalled()
      expect(viewModeGuards.hasDeferredWrite).toBe(false)
    })
  })

  describe('next session after an OIDC principal swap in the same tab', () => {
    it("reconciles to the SWAPPED-IN user's own server viewMode", async () => {
      const readSpy = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'basic' }))
      signIn()
      const sessionA = renderViewMode()
      await waitFor(() => expect(viewModeGuards.hasReconciled).toBe(true))
      sessionA.unmount()

      readSpy.mockResolvedValue(prefs({ viewMode: 'advanced' }))
      signInAsOtherPrincipal()

      expect(viewModeGuards.hasReconciled).toBe(false)
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()

      const sessionB = renderViewMode()
      await waitFor(() => expect(sessionB.result.current.mode).toBe('advanced'))
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it("does not flush the swapped-out user's deferred write into the new account", async () => {
      const readSpy = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'basic', onboarding: { checklistDismissed: true } }))
      const writeSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('offline'))
      signIn()
      const sessionA = renderViewMode()
      await waitFor(() => expect(readSpy).toHaveBeenCalled())
      await act(async () => {
        await sessionA.result.current.setMode('advanced')
      })
      expect(viewModeGuards.hasDeferredWrite).toBe(true)
      expect(useViewModeStore.getState().mode).toBe('advanced')
      sessionA.unmount()

      readSpy.mockResolvedValue(prefs({ viewMode: 'basic' }))
      writeSpy.mockResolvedValue(prefs({ viewMode: 'basic' }))
      writeSpy.mockClear()
      signInAsOtherPrincipal()

      const sessionB = renderViewMode()
      await waitFor(() => expect(sessionB.result.current.mode).toBe('basic'))
      await act(async () => {
        await Promise.resolve()
      })
      expect(writeSpy).not.toHaveBeenCalled()
      expect(viewModeGuards.hasDeferredWrite).toBe(false)
    })
  })

  describe('401 interceptor', () => {
    it('tears down the view-mode session, not just the auth store', async () => {
      signIn()
      useViewModeStore.getState().setMode('advanced')
      viewModeGuards.hasReconciled = true
      viewModeGuards.hasDeferredWrite = true
      queryClient.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'advanced' }))

      server.use(
        http.get('/api/end-session-401-probe', () =>
          HttpResponse.json({ title: 'Unauthorized', status: 401 }, { status: 401 }),
        ),
      )
      await expect(
        apiRequest({ url: '/api/end-session-401-probe', method: 'GET' }, z.unknown()),
      ).rejects.toThrow()

      expect(useAuthStore.getState().status).toBe('anonymous')
      expect(useViewModeStore.getState().mode).toBe('basic')
      expect(viewModeGuards.hasReconciled).toBe(false)
      expect(viewModeGuards.hasDeferredWrite).toBe(false)
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBeNull()
      expect(queryClient.getQueryData(queryKeys.userPreferences.me)).toBeUndefined()
    })

    it('does not destroy the mode cache on a cold-boot 401, before any sign-in', async () => {
      expect(useAuthStore.getState().status).toBe('unknown')
      storage.setItem(VIEW_MODE_STORAGE_KEY, 'advanced')
      resetViewModeStore()

      server.use(
        http.get('/api/end-session-cold-boot-401-probe', () =>
          HttpResponse.json({ title: 'Unauthorized', status: 401 }, { status: 401 }),
        ),
      )
      await expect(
        apiRequest({ url: '/api/end-session-cold-boot-401-probe', method: 'GET' }, z.unknown()),
      ).rejects.toThrow()

      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })
  })
})
