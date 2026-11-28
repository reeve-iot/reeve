import React from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, renderHook, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import type { NavigationGroup, NavigationItem } from '../layout/pluginNav'
import { buildUser } from '../../test/fixtures'
import type { UserPreferencesResponse } from '../../contracts/generated/dashboards'
import { VIEW_MODE_STORAGE_KEY } from './viewMode'
import { resetViewModeStore, useViewModeStore } from './viewModeStore'
import { useViewMode } from './useViewMode'
import { flushPending, yieldMacrotask } from '../../test/settle'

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

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function wrapper(client: QueryClient) {
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return React.createElement(QueryClientProvider, { client }, children)
  }
}

const prefs = (customProperties: Record<string, unknown>): UserPreferencesResponse => ({
  favoriteDeviceIds: [],
  customProperties,
})

const preferencesQueryOptionsForTest = {
  queryKey: queryKeys.userPreferences.me,
  queryFn: ({ signal }: { signal: AbortSignal }) => apiClient.users.getMyPreferences(signal),
}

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
  {
    label: 'Home',
    items: [item('/app/devices', 'Devices', { requiredPermissions: ['devices.view'] })],
  },
  {
    label: 'System',
    items: [
      item('/app/admin/plugins', 'Integrations', {
        basicHidden: true,
        advancedOnly: true,
        requiredPermissions: ['integrations.manage'],
      }),
      item('/app/logical-devices', 'Logical Devices', { basicHidden: true, advancedOnly: true }),
    ],
  },
]

function signInOperator() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'integrations.manage']))
}

function signInResident() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

function renderViewMode(client: QueryClient) {
  return renderHook(() => useViewMode({ navGroups, dashboardItem }), { wrapper: wrapper(client) })
}

describe('useViewMode', () => {
  let storage: Storage

  beforeEach(() => {
    storage = createMemoryStorage()
    vi.stubGlobal('localStorage', storage)
    resetViewModeStore()
    signInOperator()
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  describe('bootstrap reconcile', () => {
    it('reconciles the store to the server mode once preferences load', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await waitFor(() => expect(result.current.mode).toBe('advanced'))
      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    })

    it('does not clobber a setMode fired during the bootstrap window', async () => {
      const pendingRead = deferred<UserPreferencesResponse>()
      vi.spyOn(apiClient.users, 'getMyPreferences').mockReturnValue(pendingRead.promise)
      const pendingWrite = deferred<UserPreferencesResponse>()
      const updateSpy = vi.spyOn(apiClient.users, 'updateMyPreferences').mockReturnValue(pendingWrite.promise)
      const client = createClient()

      const { result } = renderViewMode(client)
      expect(result.current.mode).toBe('basic')

      let setModeCall!: Promise<void>
      act(() => {
        setModeCall = result.current.setMode('advanced')
      })
      expect(useViewModeStore.getState().mode).toBe('advanced')

      const serverBag = { viewMode: 'basic', onboarding: { checklistDismissed: true } }
      await act(async () => {
        pendingRead.resolve(prefs(serverBag))
        await pendingRead.promise
      })
      await waitFor(() => expect(updateSpy).toHaveBeenCalled())
      expect(client.getQueryData(queryKeys.userPreferences.me)).toEqual(prefs(serverBag))

      expect(result.current.mode).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
      })

      await act(async () => {
        pendingWrite.resolve(prefs({ onboarding: { checklistDismissed: true }, viewMode: 'advanced' }))
        await setModeCall
      })
      expect(result.current.mode).toBe('advanced')
    })

    it('does not reconcile a second time after the bootstrap read', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('advanced'))

      await act(async () => {
        client.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'basic' }))
        await yieldMacrotask()
      })
      expect(client.getQueryData(queryKeys.userPreferences.me)).toEqual(prefs({ viewMode: 'basic' }))

      expect(result.current.mode).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it('does not revert a mode the user chose after the bootstrap reconcile', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'basic' }))
      vi.spyOn(apiClient.users, 'updateMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))

      await act(async () => {
        await result.current.setMode('advanced')
      })
      expect(result.current.mode).toBe('advanced')

      await act(async () => {
        client.setQueryData(queryKeys.userPreferences.me, prefs({ viewMode: 'basic' }))
        await yieldMacrotask()
      })
      expect(client.getQueryData(queryKeys.userPreferences.me)).toEqual(prefs({ viewMode: 'basic' }))

      expect(result.current.mode).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })
  })

  describe('shared reconcile guards across instances', () => {
    it('does not let a second instance clobber a setMode fired during the bootstrap window', async () => {
      const pendingRead = deferred<UserPreferencesResponse>()
      vi.spyOn(apiClient.users, 'getMyPreferences').mockReturnValue(pendingRead.promise)
      const pendingWrite = deferred<UserPreferencesResponse>()
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockReturnValue(pendingWrite.promise)
      const client = createClient()

      const instanceA = renderViewMode(client)
      const instanceB = renderViewMode(client)
      expect(instanceA.result.current.mode).toBe('basic')
      expect(instanceB.result.current.mode).toBe('basic')

      let setModeCall!: Promise<void>
      act(() => {
        setModeCall = instanceA.result.current.setMode('advanced')
      })
      expect(useViewModeStore.getState().mode).toBe('advanced')

      const serverBag = { viewMode: 'basic', onboarding: { checklistDismissed: true } }
      await act(async () => {
        pendingRead.resolve(prefs(serverBag))
        await pendingRead.promise
        await yieldMacrotask()
      })
      expect(client.getQueryData(queryKeys.userPreferences.me)).toEqual(prefs(serverBag))

      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(instanceA.result.current.mode).toBe('advanced')
      expect(instanceB.result.current.mode).toBe('advanced')

      await waitFor(() => expect(updateSpy).toHaveBeenCalled())
      expect(updateSpy).toHaveBeenCalledTimes(1)
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
      })

      await act(async () => {
        pendingWrite.resolve(prefs({ onboarding: { checklistDismissed: true }, viewMode: 'advanced' }))
        await setModeCall
      })
      expect(instanceA.result.current.mode).toBe('advanced')
      expect(instanceB.result.current.mode).toBe('advanced')
    })

    it('does not let a later-mounted instance re-run the bootstrap reconcile', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      vi.spyOn(apiClient.users, 'updateMyPreferences').mockRejectedValue(new Error('write failed'))
      const client = createClient()

      const first = renderViewMode(client)
      await waitFor(() => expect(first.result.current.mode).toBe('advanced'))

      await act(async () => {
        await first.result.current.setMode('basic')
      })
      expect(useViewModeStore.getState().mode).toBe('basic')

      const second = renderViewMode(client)
      await flushPending()
      expect(client.getQueryData(queryKeys.userPreferences.me)).toEqual(prefs({ viewMode: 'advanced' }))

      expect(useViewModeStore.getState().mode).toBe('basic')
      expect(second.result.current.mode).toBe('basic')
      expect(first.result.current.mode).toBe('basic')
    })

    it('flushes a deferred write exactly once across instances', async () => {
      const getSpy = vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('offline'))
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const instanceA = renderViewMode(client)
      const instanceB = renderViewMode(client)

      await act(async () => {
        await instanceA.result.current.setMode('advanced')
      })
      expect(updateSpy).not.toHaveBeenCalled()

      getSpy.mockResolvedValue(prefs({ onboarding: { checklistDismissed: true } }))
      await act(async () => {
        await client.refetchQueries({ queryKey: queryKeys.userPreferences.me })
        await yieldMacrotask()
      })

      await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
      })
      expect(instanceA.result.current.mode).toBe('advanced')
      expect(instanceB.result.current.mode).toBe('advanced')
    })
  })

  describe('persistence', () => {
    it('setMode merges viewMode onto the loaded baseline, preserving sibling customProperties', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(
        prefs({ onboarding: { checklistDismissed: true }, someOtherFeature: 'keep-me' }),
      )
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))

      await act(async () => {
        await result.current.setMode('advanced')
      })

      expect(updateSpy).toHaveBeenCalledTimes(1)
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: {
          onboarding: { checklistDismissed: true },
          someOtherFeature: 'keep-me',
          viewMode: 'advanced',
        },
      })
      expect(Object.keys(updateSpy.mock.calls[0][0]).sort()).toEqual([
        'customProperties',
        'favoriteDeviceIds',
      ])
    })

    it('setMode carries the baseline favourites through verbatim, never an empty list', async () => {
      const favourites = [
        '11111111-1111-4111-8111-111111111111',
        '22222222-2222-4222-8222-222222222222',
      ]
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
        favoriteDeviceIds: favourites,
        customProperties: { someOtherFeature: 'keep-me' },
      })
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))

      await act(async () => {
        await result.current.setMode('advanced')
      })

      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: favourites,
        customProperties: { someOtherFeature: 'keep-me', viewMode: 'advanced' },
      })
    })

    it('setMode ensures the baseline before writing when the prefs cache is cold', async () => {
      const pending = deferred<UserPreferencesResponse>()
      const getSpy = vi.spyOn(apiClient.users, 'getMyPreferences').mockReturnValue(pending.promise)
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      let setModeCall!: Promise<void>
      act(() => {
        setModeCall = result.current.setMode('advanced')
      })
      expect(updateSpy).not.toHaveBeenCalled()

      await act(async () => {
        pending.resolve(prefs({ onboarding: { checklistDismissed: true } }))
        await setModeCall
      })

      expect(getSpy).toHaveBeenCalled()
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
      })
    })

    it('emits no updateMyPreferences write at all when the baseline cannot be loaded', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('offline'))
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await act(async () => {
        await result.current.setMode('advanced')
      })

      expect(updateSpy).not.toHaveBeenCalled()
      expect(result.current.mode).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it('flushes the deferred write on the next successful setMode, merged on the loaded baseline', async () => {
      const getSpy = vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('offline'))
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'basic' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await act(async () => {
        await result.current.setMode('advanced')
      })
      expect(updateSpy).not.toHaveBeenCalled()

      getSpy.mockResolvedValue(prefs({ onboarding: { checklistDismissed: true } }))
      await act(async () => {
        await result.current.setMode('basic')
      })

      expect(updateSpy).toHaveBeenCalledTimes(1)
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'basic' },
      })
    })

    it('flushes the deferred write when the preferences query later succeeds', async () => {
      const getSpy = vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('offline'))
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await act(async () => {
        await result.current.setMode('advanced')
      })
      expect(updateSpy).not.toHaveBeenCalled()

      getSpy.mockResolvedValue(prefs({ onboarding: { checklistDismissed: true } }))
      await act(async () => {
        await client.refetchQueries({ queryKey: queryKeys.userPreferences.me })
      })

      await waitFor(() => expect(updateSpy).toHaveBeenCalledTimes(1))
      expect(updateSpy).toHaveBeenCalledWith({
        favoriteDeviceIds: [],
        customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
      })
      expect(result.current.mode).toBe('advanced')
    })

    it('seeds the committed viewMode into the prefs cache even when the invalidation refetch fails', async () => {
      const getSpy = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockResolvedValue(prefs({ onboarding: { checklistDismissed: false } }))
      const updateSpy = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockResolvedValue(prefs({ onboarding: { checklistDismissed: false }, viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))

      getSpy.mockRejectedValue(new Error('offline'))

      await act(async () => {
        await result.current.setMode('advanced')
      })
      expect(updateSpy).toHaveBeenCalledTimes(1)

      const cached = client.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)
      expect(cached?.customProperties).toEqual({
        onboarding: { checklistDismissed: false },
        viewMode: 'advanced',
      })

      const siblingBaseline = await client.ensureQueryData(preferencesQueryOptionsForTest)
      const siblingPayload = {
        favoriteDeviceIds: siblingBaseline.favoriteDeviceIds,
        customProperties: {
          ...(siblingBaseline.customProperties ?? {}),
          'onboarding.checklistDismissed': true,
        },
      }
      expect(siblingPayload.customProperties.viewMode).toBe('advanced')
    })

    it('seeds only viewMode, never the response echo, so a newer favourites list survives', async () => {
      const older = ['11111111-1111-4111-8111-111111111111']
      const newer = [
        '11111111-1111-4111-8111-111111111111',
        '22222222-2222-4222-8222-222222222222',
      ]
      const getSpy = vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
        favoriteDeviceIds: older,
        customProperties: { onboarding: { checklistDismissed: true } },
      })
      const pendingWrite = deferred<UserPreferencesResponse>()
      vi.spyOn(apiClient.users, 'updateMyPreferences').mockReturnValue(pendingWrite.promise)
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))
      getSpy.mockRejectedValue(new Error('offline'))

      let setModeCall!: Promise<void>
      act(() => {
        setModeCall = result.current.setMode('advanced')
      })

      await act(async () => {
        client.setQueryData(queryKeys.userPreferences.me, {
          favoriteDeviceIds: newer,
          customProperties: { onboarding: { checklistDismissed: true } },
        })
        await yieldMacrotask()
      })

      await act(async () => {
        pendingWrite.resolve({
          favoriteDeviceIds: older,
          customProperties: { onboarding: { checklistDismissed: true }, viewMode: 'advanced' },
        })
        await setModeCall
      })

      const cached = client.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)
      expect(cached?.favoriteDeviceIds).toEqual(newer)
      expect(cached?.customProperties).toEqual({
        onboarding: { checklistDismissed: true },
        viewMode: 'advanced',
      })
    })

    it('keeps the optimistic mode for the session when the server write fails', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(
        prefs({ onboarding: { checklistDismissed: true } }),
      )
      vi.spyOn(apiClient.users, 'updateMyPreferences').mockRejectedValue(new Error('write failed'))
      const client = createClient()

      const { result } = renderViewMode(client)
      await waitFor(() => expect(result.current.mode).toBe('basic'))

      await act(async () => {
        await expect(result.current.setMode('advanced')).resolves.toBeUndefined()
      })

      expect(result.current.mode).toBe('advanced')
      expect(useViewModeStore.getState().mode).toBe('advanced')
      expect(storage.getItem(VIEW_MODE_STORAGE_KEY)).toBe('advanced')
    })
  })

  describe('effective mode gating', () => {
    it('returns the stored advanced mode for a user who can use advanced', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await waitFor(() => expect(result.current.canUseAdvanced).toBe(true))
      await waitFor(() => expect(result.current.mode).toBe('advanced'))
    })

    it('returns basic when canUseAdvanced is false even though the store holds advanced', async () => {
      signInResident()
      storage.setItem(VIEW_MODE_STORAGE_KEY, 'advanced')
      resetViewModeStore()
      vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue(prefs({ viewMode: 'advanced' }))
      const client = createClient()

      const { result } = renderViewMode(client)

      await waitFor(() => expect(useViewModeStore.getState().mode).toBe('advanced'))
      expect(result.current.canUseAdvanced).toBe(false)
      expect(result.current.mode).toBe('basic')
    })
  })

  describe('graceful degradation', () => {
    it('keeps the app in Basic and does not throw when the preferences fetch fails', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockRejectedValue(new Error('prefs unavailable'))
      const client = createClient()

      const { result } = renderViewMode(client)

      await waitFor(() => expect(result.current.canUseAdvanced).toBe(true))
      expect(result.current.mode).toBe('basic')
      expect(useViewModeStore.getState().mode).toBe('basic')
    })
  })
})
