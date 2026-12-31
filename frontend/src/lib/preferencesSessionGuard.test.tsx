import { QueryClientProvider } from '@tanstack/react-query'
import { render, screen, waitFor, act } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { MemoryRouter } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { FavouriteStar } from '../components/FavouriteStar'
import type { UserPreferencesResponse } from '../contracts/generated/dashboards'
import { useAuthStore } from '../features/auth/authStore'
import { endSession } from '../features/auth/endSession'
import { NextStepsChecklistCard } from '../features/dashboard/components/NextStepsChecklistCard'
import { resetViewModeStore } from '../features/viewMode/viewModeStore'
import { buildUser } from '../test/fixtures'
import { apiClient } from './api'
import { ApiError } from './http'
import { queryClient } from './queryClient'
import { queryKeys } from './queryKeys'
import { flushPending, yieldMacrotask } from '../test/settle'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OUTGOING_FAVOURITE = '22222222-2222-4222-8222-222222222222'
const DEVICE_NAME = 'Lampa w salonie'
const OUTGOING_BAG = { viewMode: 'advanced', 'onboarding.checklistDismissed': false }

const outgoingPreferences = (): UserPreferencesResponse => ({
  favoriteDeviceIds: [OUTGOING_FAVOURITE, DEVICE_ID],
  customProperties: { ...OUTGOING_BAG },
})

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
  promise.catch(() => {})
  return { promise, resolve, reject }
}

function stubPreferences() {
  const read = vi.spyOn(apiClient.users, 'getMyPreferences')
  read.mockImplementationOnce(async () => outgoingPreferences())
  read.mockImplementation(() => new Promise<UserPreferencesResponse>(() => {}))
  const pendingWrite = deferred<UserPreferencesResponse>()
  const write = vi
    .spyOn(apiClient.users, 'updateMyPreferences')
    .mockReturnValue(pendingWrite.promise)
  const unstar = vi
    .spyOn(apiClient.users, 'removeMyFavourite')
    .mockReturnValue(pendingWrite.promise)
  return { read, write, unstar, pendingWrite }
}

const cachedPreferences = () =>
  queryClient.getQueryData<UserPreferencesResponse>(queryKeys.userPreferences.me)

const star = () => screen.getByRole('button', { name: new RegExp(`favourites: ${DEVICE_NAME}$`) })

async function flushSettleChain() {
  await flushPending()
}

describe('a preferences write that outlives its session', () => {
  beforeEach(() => {
    vi.stubGlobal('localStorage', createMemoryStorage())
    resetViewModeStore()
    useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
    queryClient.clear()
  })

  describe('the Basic favourite star (components/FavouriteStar.tsx)', () => {
    it('does not re-seed the cleared cache when the write settles after the session ended', async () => {
      const { unstar, pendingWrite } = stubPreferences()
      const user = setupUser()

      render(
        <QueryClientProvider client={queryClient}>
          <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(star())
      await waitFor(() => expect(unstar).toHaveBeenCalledTimes(1))
      expect(cachedPreferences()?.customProperties).toMatchObject(OUTGOING_BAG)

      act(() => {
        endSession()
      })
      expect(cachedPreferences()).toBeUndefined()

      await act(async () => {
        pendingWrite.reject(new ApiError('Unauthorized', 401))
        await yieldMacrotask()
      })
      await flushSettleChain()

      expect(cachedPreferences()).toBeUndefined()

      act(() => {
        useAuthStore.getState().setAuthenticated({ ...buildUser(['devices.view']), id: 'b-user-id' })
      })
      expect(cachedPreferences()).toBeUndefined()
    })

    it('still restores the snapshot when the write fails inside a LIVE session', async () => {
      const { unstar, pendingWrite } = stubPreferences()
      const user = setupUser()

      render(
        <QueryClientProvider client={queryClient}>
          <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
        </QueryClientProvider>,
      )
      await waitFor(() => expect(star()).toBeEnabled())

      await user.click(star())
      await waitFor(() => expect(unstar).toHaveBeenCalledTimes(1))
      expect(cachedPreferences()?.favoriteDeviceIds).not.toContain(DEVICE_ID)

      await act(async () => {
        pendingWrite.reject(new ApiError('Forbidden', 403))
        await yieldMacrotask()
      })
      await flushSettleChain()

      expect(cachedPreferences()?.favoriteDeviceIds).toEqual([OUTGOING_FAVOURITE, DEVICE_ID])
      expect(cachedPreferences()?.customProperties).toMatchObject(OUTGOING_BAG)
    })
  })

  describe('the onboarding Dismiss write (features/dashboard/components/NextStepsChecklistCard.tsx)', () => {
    it('does not re-seed the cleared cache when the write settles after the session ended', async () => {
      const { write, pendingWrite } = stubPreferences()
      const user = setupUser()

      render(
        <QueryClientProvider client={queryClient}>
          <MemoryRouter>
            <NextStepsChecklistCard />
          </MemoryRouter>
        </QueryClientProvider>,
      )

      const dismiss = await screen.findByRole('button', { name: 'Dismiss' })
      await user.click(dismiss)
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(cachedPreferences()).toBeDefined()

      act(() => {
        endSession()
      })
      expect(cachedPreferences()).toBeUndefined()

      await act(async () => {
        pendingWrite.reject(new ApiError('Unauthorized', 401))
        await yieldMacrotask()
      })
      await flushSettleChain()

      expect(cachedPreferences()).toBeUndefined()
    })

    it('does not re-seed the cache after a pending-password-change session ends', async () => {
      const { write, pendingWrite } = stubPreferences()
      const user = setupUser()

      render(
        <QueryClientProvider client={queryClient}>
          <MemoryRouter>
            <NextStepsChecklistCard />
          </MemoryRouter>
        </QueryClientProvider>,
      )

      await user.click(await screen.findByRole('button', { name: 'Dismiss' }))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(cachedPreferences()).toBeDefined()

      act(() => {
        useAuthStore.getState().setPendingPasswordChange()
        endSession()
      })
      expect(cachedPreferences()).toBeUndefined()

      await act(async () => {
        pendingWrite.reject(new ApiError('Unauthorized', 401))
        await yieldMacrotask()
      })
      await flushSettleChain()

      expect(cachedPreferences()).toBeUndefined()
    })
  })
})
