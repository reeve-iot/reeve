import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { FavouriteStar } from '../components/FavouriteStar'
import type { UpdateUserPreferencesRequest, UserPreferencesResponse } from '../contracts/generated/dashboards'
import { useAuthStore } from '../features/auth/authStore'
import { NextStepsChecklistCard } from '../features/dashboard/components/NextStepsChecklistCard'
import type { NavigationGroup, NavigationItem } from '../features/layout/pluginNav'
import { useViewMode } from '../features/viewMode/useViewMode'
import { resetViewModeStore, useViewModeStore } from '../features/viewMode/viewModeStore'
import { buildUser } from '../test/fixtures'
import { apiClient } from './api'
import { queryClient as appQueryClient } from './queryClient'
import { queryKeys } from './queryKeys'
import { flushPending, yieldMacrotask } from '../test/settle'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OTHER_FAVOURITE = '22222222-2222-4222-8222-222222222222'
const DEVICE_NAME = 'Lampa w salonie'

const prefs = (
  favoriteDeviceIds: string[],
  customProperties: Record<string, unknown> = {},
): UserPreferencesResponse => ({ favoriteDeviceIds, customProperties })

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

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  promise.catch(() => {})
  return { promise, resolve, reject }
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

function ModeAndStar() {
  const { setMode } = useViewMode({ navGroups, dashboardItem })
  return (
    <>
      <button
        type="button"
        onClick={() => {
          void setMode('advanced')
        }}
      >
        Przełącz na zaawansowany
      </button>
      <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
    </>
  )
}

const modeToggle = () => screen.getByRole('button', { name: 'Przełącz na zaawansowany' })
const star = () => screen.getByRole('button', { name: new RegExp(`favourites: ${DEVICE_NAME}$`) })

const bagWrites = (calls: [UpdateUserPreferencesRequest][]) =>
  calls.map(([payload]) => payload).filter((payload) => payload.customProperties !== undefined)

describe('favourites mutation lock', () => {
  beforeEach(() => {
    vi.stubGlobal('localStorage', createMemoryStorage())
    resetViewModeStore()
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view', 'integrations.manage']))
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  describe('the view-mode persistence write is enrolled', () => {
    it('locks the star while a view-mode write is in flight', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const pendingWrite = deferred<UserPreferencesResponse>()
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockReturnValue(pendingWrite.promise)
      const user = setupUser()

      render(
        <QueryClientProvider client={createClient()}>
          <ModeAndStar />
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(modeToggle())
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write.mock.calls[0][0].customProperties).toMatchObject({ viewMode: 'advanced' })

      expect(star()).toBeDisabled()
      fireEvent.click(star())
      expect(write).toHaveBeenCalledTimes(1)

      await act(async () => {
        pendingWrite.resolve(prefs([OTHER_FAVOURITE], { viewMode: 'advanced' }))
        await pendingWrite.promise
      })
      await waitFor(() => expect(star()).toBeEnabled())
    })

    it('does not roll a newer favourites list back into the cache', async () => {
      let stored = prefs([OTHER_FAVOURITE])
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () => ({
        favoriteDeviceIds: [...stored.favoriteDeviceIds],
        customProperties: { ...stored.customProperties },
      }))
      const pendingWrite = deferred<UserPreferencesResponse>()
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockReturnValue(pendingWrite.promise)
      const client = createClient()
      const user = setupUser()

      render(
        <QueryClientProvider client={client}>
          <ModeAndStar />
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(modeToggle())
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write.mock.calls[0][0].favoriteDeviceIds).toEqual([OTHER_FAVOURITE])

      stored = prefs([OTHER_FAVOURITE, DEVICE_ID])
      await act(async () => {
        client.setQueryData(queryKeys.userPreferences.me, prefs([OTHER_FAVOURITE, DEVICE_ID]))
        await yieldMacrotask()
      })

      await act(async () => {
        pendingWrite.resolve(prefs([OTHER_FAVOURITE], { viewMode: 'advanced' }))
        await pendingWrite.promise
        await yieldMacrotask()
      })

      await waitFor(() => {
        const cached = client.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)
        expect(cached?.favoriteDeviceIds).toContain(DEVICE_ID)
      })
      await waitFor(() =>
        expect(star()).toHaveAccessibleName(`Remove from favourites: ${DEVICE_NAME}`),
      )
      expect(useViewModeStore.getState().mode).toBe('advanced')
    })

    it('cannot re-commit a favourites write the user saw FAIL', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const starWrite = deferred<UserPreferencesResponse>()
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockImplementationOnce(() => starWrite.promise)
        .mockImplementation(async (request) =>
          prefs([...request.favoriteDeviceIds], { ...(request.customProperties ?? {}) }),
        )
      const user = setupUser()

      render(
        <QueryClientProvider client={createClient()}>
          <ModeAndStar />
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(star())
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write.mock.calls[0][0].favoriteDeviceIds).toEqual([OTHER_FAVOURITE, DEVICE_ID])

      await user.click(modeToggle())
      expect(write).toHaveBeenCalledTimes(1)

      await act(async () => {
        starWrite.reject(new Error('preferences write rejected'))
        await yieldMacrotask()
      })

      await waitFor(() =>
        expect(star()).toHaveAccessibleName(`Add to favourites: ${DEVICE_NAME}`),
      )
      await waitFor(() => expect(bagWrites(write.mock.calls)).toHaveLength(1))
      const viewModeWrite = bagWrites(write.mock.calls)[0]
      expect(viewModeWrite.customProperties).toMatchObject({ viewMode: 'advanced' })
      expect(viewModeWrite.favoriteDeviceIds).toEqual([OTHER_FAVOURITE])
      expect(viewModeWrite.favoriteDeviceIds).not.toContain(DEVICE_ID)
    })
  })

  describe('the checklist dismiss write is enrolled', () => {
    it('locks the star while the Dismiss write is in flight', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const pendingWrite = deferred<UserPreferencesResponse>()
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockReturnValue(pendingWrite.promise)
      const user = setupUser()

      render(
        <QueryClientProvider client={createClient()}>
          <MemoryRouter>
            <NextStepsChecklistCard />
            <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
          </MemoryRouter>
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(screen.getByRole('button', { name: 'Dismiss' }))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write.mock.calls[0][0].customProperties).toMatchObject({
        'onboarding.checklistDismissed': true,
      })

      expect(star()).toBeDisabled()
      fireEvent.click(star())
      expect(write).toHaveBeenCalledTimes(1)

      await act(async () => {
        pendingWrite.resolve(prefs([OTHER_FAVOURITE], { 'onboarding.checklistDismissed': true }))
        await pendingWrite.promise
      })
      await waitFor(() => expect(star()).toBeEnabled())
    })

    it('holds the Dismiss write until the favourites write settles, then sends the rolled-back list', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const starWrite = deferred<UserPreferencesResponse>()
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockImplementationOnce(() => starWrite.promise)
        .mockImplementation(async (request) =>
          prefs([...request.favoriteDeviceIds], { ...(request.customProperties ?? {}) }),
        )
      const user = setupUser()

      render(
        <QueryClientProvider client={createClient()}>
          <MemoryRouter>
            <NextStepsChecklistCard />
            <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
          </MemoryRouter>
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(star())
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write.mock.calls[0][0].favoriteDeviceIds).toEqual([OTHER_FAVOURITE, DEVICE_ID])

      await user.click(screen.getByRole('button', { name: 'Dismiss' }))
      expect(write).toHaveBeenCalledTimes(1)

      await act(async () => {
        starWrite.reject(new Error('preferences write rejected'))
        await yieldMacrotask()
      })

      await waitFor(() =>
        expect(star()).toHaveAccessibleName(`Add to favourites: ${DEVICE_NAME}`),
      )
      await waitFor(() => expect(bagWrites(write.mock.calls)).toHaveLength(1))
      const dismissWrite = bagWrites(write.mock.calls)[0]
      expect(dismissWrite.customProperties).toMatchObject({
        'onboarding.checklistDismissed': true,
      })
      expect(dismissWrite.favoriteDeviceIds).toEqual([OTHER_FAVOURITE])
      expect(dismissWrite.favoriteDeviceIds).not.toContain(DEVICE_ID)
    })
  })

  describe('a deferred view-mode write stays silent', () => {
    it('raises no global error notification when the view-mode write fails', async () => {
      appQueryClient.clear()
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('preferences write rejected'))
      const notifications: unknown[] = []
      const listener = (event: Event) => notifications.push((event as CustomEvent).detail)
      window.addEventListener('reeve:notification', listener)
      const user = setupUser()

      try {
        render(
          <QueryClientProvider client={appQueryClient}>
            <ModeAndStar />
          </QueryClientProvider>,
        )
        await waitFor(() => expect(star()).toBeEnabled())

        await user.click(modeToggle())
        await waitFor(() => expect(write).toHaveBeenCalled())
        await flushPending()

        expect(notifications).toEqual([])
        await waitFor(() => expect(write.mock.results[0].value).rejects.toThrow())
        expect(useViewModeStore.getState().mode).toBe('advanced')
      } finally {
        window.removeEventListener('reeve:notification', listener)
        appQueryClient.clear()
      }
    })
  })

  describe('a failed Dismiss is reported, not silent', () => {
    it('emits a global error notification when the Dismiss write fails', async () => {
      appQueryClient.clear()
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE]),
      )
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('preferences write rejected'))
      const notifications: unknown[] = []
      const listener = (event: Event) => notifications.push((event as CustomEvent).detail)
      window.addEventListener('reeve:notification', listener)
      const unhandled: unknown[] = []
      const onUnhandled = (reason: unknown) => unhandled.push(reason)
      process.on('unhandledRejection', onUnhandled)
      const user = setupUser()

      try {
        render(
          <QueryClientProvider client={appQueryClient}>
            <MemoryRouter>
              <NextStepsChecklistCard />
            </MemoryRouter>
          </QueryClientProvider>,
        )
        const dismiss = await screen.findByRole('button', { name: 'Dismiss' })

        await user.click(dismiss)
        await waitFor(() => expect(write).toHaveBeenCalled())
        await flushPending()

        await waitFor(() => expect(notifications).toHaveLength(1))
        expect(notifications[0]).toMatchObject({
          level: 'error',
          title: 'Command failed',
          message: 'preferences write rejected',
        })
        await expect(write.mock.results[0].value).rejects.toThrow('preferences write rejected')

        expect(screen.getByRole('button', { name: 'Dismiss' })).toBeInTheDocument()
        expect(
          appQueryClient.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)
            ?.customProperties?.['onboarding.checklistDismissed'],
        ).toBeUndefined()

        await flushPending()
        expect(unhandled).toEqual([])
      } finally {
        process.off('unhandledRejection', onUnhandled)
        window.removeEventListener('reeve:notification', listener)
        appQueryClient.clear()
      }
    })
  })
})
