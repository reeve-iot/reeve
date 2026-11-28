import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { UserPreferencesResponse } from '../contracts/generated/dashboards'
import { useAuthStore } from '../features/auth/authStore'
import { resetViewModeStore, useViewModeStore } from '../features/viewMode/viewModeStore'
import type { AutomationNotification } from '../features/devices/useDeviceRealtimeSync'
import { apiClient } from '../lib/api'
import { createGlobalMutationCache } from '../lib/queryClient'
import { buildUser } from '../test/fixtures'
import { FavouriteStar } from './FavouriteStar'

const DEVICE_ID = '11111111-1111-4111-8111-111111111111'
const OTHER_FAVOURITE_A = '22222222-2222-4222-8222-222222222222'
const OTHER_FAVOURITE_B = '33333333-3333-4333-8333-333333333333'
const SECOND_DEVICE_ID = '44444444-4444-4444-8444-444444444444'
const DEVICE_NAME = 'Lampa w salonie'
const SECOND_DEVICE_NAME = 'Lampa w kuchni'
const FAVOURITES_TILE_NAME = 'Lampa w salonie (Favourites)'
const ROOM_TILE_NAME = 'Lampa w salonie (Salon)'

const SERVER_BAG = { viewMode: 'basic', onboarding: { checklistDismissed: true } }

const prefs = (favoriteDeviceIds: string[]): UserPreferencesResponse => ({
  favoriteDeviceIds,
  customProperties: { ...SERVER_BAG },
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

function createClient() {
  return new QueryClient({
    mutationCache: createGlobalMutationCache(),
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function captureNotifications(): { events: AutomationNotification[]; stop: () => void } {
  const events: AutomationNotification[] = []
  const listener = (event: Event) => {
    events.push((event as CustomEvent<AutomationNotification>).detail)
  }
  window.addEventListener('reeve:notification', listener)
  return { events, stop: () => window.removeEventListener('reeve:notification', listener) }
}

function renderStar(props: { deviceName?: string } = {}) {
  return render(
    <QueryClientProvider client={createClient()}>
      <FavouriteStar deviceId={DEVICE_ID} {...props} />
    </QueryClientProvider>,
  )
}

function renderTwoStars() {
  return render(
    <QueryClientProvider client={createClient()}>
      <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
      <FavouriteStar deviceId={SECOND_DEVICE_ID} deviceName={SECOND_DEVICE_NAME} />
    </QueryClientProvider>,
  )
}

function renderDuplicateStars() {
  return render(
    <QueryClientProvider client={createClient()}>
      <FavouriteStar deviceId={DEVICE_ID} deviceName={FAVOURITES_TILE_NAME} />
      <FavouriteStar deviceId={DEVICE_ID} deviceName={ROOM_TILE_NAME} />
    </QueryClientProvider>,
  )
}

const starFor = (deviceName: string) =>
  screen.getByRole('button', {
    name: new RegExp(`favourites: ${deviceName.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}$`),
  })

function stubPreferences(favoriteDeviceIds: string[]) {
  const read = vi
    .spyOn(apiClient.users, 'getMyPreferences')
    .mockImplementation(async () => prefs(favoriteDeviceIds))
  const write = vi
    .spyOn(apiClient.users, 'updateMyPreferences')
    .mockImplementation(async (request) => prefs([...request.favoriteDeviceIds]))
  return { read, write }
}

const star = () => screen.getByRole('button', { name: /favourites/i })
const addStar = () => screen.findByRole('button', { name: /^Add to favourites/ })
const removeStar = () => screen.findByRole('button', { name: /^Remove from favourites/ })

function signInResident() {
  useAuthStore.getState().setAuthenticated(buildUser(['devices.view']))
}

describe('FavouriteStar', () => {
  beforeEach(() => {
    vi.stubGlobal('localStorage', createMemoryStorage())
    resetViewModeStore()
    useViewModeStore.getState().setMode('basic')
    signInResident()
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  describe('toggling', () => {
    it('adds the device to the existing favourites and keeps every other favourite', async () => {
      const { write } = stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])
      const user = setupUser()

      renderStar()

      await user.click(await addStar())

      await waitFor(() =>
        expect(write).toHaveBeenCalledWith({
          favoriteDeviceIds: [OTHER_FAVOURITE_A, OTHER_FAVOURITE_B, DEVICE_ID],
        }),
      )
      expect(write).toHaveBeenCalledTimes(1)
    })

    it('removes the device from the existing favourites and keeps every other favourite', async () => {
      const { write } = stubPreferences([OTHER_FAVOURITE_A, DEVICE_ID, OTHER_FAVOURITE_B])
      const user = setupUser()

      renderStar()

      await user.click(await removeStar())

      await waitFor(() =>
        expect(write).toHaveBeenCalledWith({
          favoriteDeviceIds: [OTHER_FAVOURITE_A, OTHER_FAVOURITE_B],
        }),
      )
      const payload = write.mock.calls[0][0]
      expect(payload.favoriteDeviceIds).toHaveLength(2)
      expect(payload.favoriteDeviceIds).not.toHaveLength(0)
    })

    it('reflects the removal optimistically, before the server responds', async () => {
      stubPreferences([OTHER_FAVOURITE_A, DEVICE_ID, OTHER_FAVOURITE_B])
      let settleWrite: (value: UserPreferencesResponse) => void = () => {}
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockImplementation(
          () =>
            new Promise<UserPreferencesResponse>((resolve) => {
              settleWrite = resolve
            }),
        )
      const user = setupUser()

      renderStar()

      await user.click(await removeStar())

      expect(write).toHaveBeenCalledTimes(1)
      expect(await addStar()).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /^Remove from favourites/ })).toBeNull()

      settleWrite(prefs([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B]))
      await waitFor(() => expect(addStar()).resolves.toBeInTheDocument())
    })

    it('restores the previous favourites in the cache when the write fails', async () => {
      const read = vi.spyOn(apiClient.users, 'getMyPreferences')
      read.mockImplementationOnce(async () => prefs([OTHER_FAVOURITE_A, DEVICE_ID]))
      read.mockImplementation(() => new Promise<UserPreferencesResponse>(() => {}))
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('preferences write rejected'))
      const user = setupUser()

      renderStar()

      await user.click(await removeStar())

      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(await removeStar()).toBeInTheDocument()
    })

    it('reports a failed favourites write through the global notification channel', async () => {
      const read = vi.spyOn(apiClient.users, 'getMyPreferences')
      read.mockImplementationOnce(async () => prefs([OTHER_FAVOURITE_A, DEVICE_ID]))
      read.mockImplementation(() => new Promise<UserPreferencesResponse>(() => {}))
      const write = vi
        .spyOn(apiClient.users, 'updateMyPreferences')
        .mockRejectedValue(new Error('preferences write rejected'))
      const user = setupUser()

      const notifications = captureNotifications()
      try {
        renderStar()

        await user.click(await removeStar())

        await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
        await waitFor(() => expect(notifications.events).toHaveLength(1))
        expect(notifications.events[0]?.level).toBe('error')
        expect(notifications.events[0]?.message).toContain('preferences write rejected')
        expect(await removeStar()).toBeInTheDocument()
      } finally {
        notifications.stop()
      }
    })
  })

  describe('cross-instance write guard', () => {
    it('disables a SIBLING star while another star’s write is in flight', async () => {
      stubPreferences([OTHER_FAVOURITE_A])
      let settleWrite: (value: UserPreferencesResponse) => void = () => {}
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences').mockImplementation(
        () =>
          new Promise<UserPreferencesResponse>((resolve) => {
            settleWrite = resolve
          }),
      )
      const user = setupUser()

      renderTwoStars()
      await waitFor(() => expect(starFor(SECOND_DEVICE_NAME)).toBeEnabled())

      await user.click(starFor(DEVICE_NAME))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))

      expect(starFor(DEVICE_NAME)).toBeDisabled()
      expect(starFor(SECOND_DEVICE_NAME)).toBeDisabled()

      settleWrite(prefs([OTHER_FAVOURITE_A, DEVICE_ID]))
      await waitFor(() => expect(starFor(SECOND_DEVICE_NAME)).toBeEnabled())
    })

    it('cannot let a sibling re-commit a write the user saw FAIL', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([OTHER_FAVOURITE_A]),
      )
      let rejectWrite: (reason: Error) => void = () => {}
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences').mockImplementation(
        () =>
          new Promise<UserPreferencesResponse>((_resolve, reject) => {
            rejectWrite = reject
          }),
      )
      const user = setupUser()

      renderTwoStars()
      await waitFor(() => expect(starFor(DEVICE_NAME)).toBeEnabled())

      await user.click(starFor(DEVICE_NAME))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(write).toHaveBeenCalledWith({
        favoriteDeviceIds: [OTHER_FAVOURITE_A, DEVICE_ID],
      })

      fireEvent.click(starFor(SECOND_DEVICE_NAME))
      expect(write).toHaveBeenCalledTimes(1)

      rejectWrite(new Error('preferences write rejected'))

      await waitFor(() =>
        expect(starFor(DEVICE_NAME)).toHaveAccessibleName(`Add to favourites: ${DEVICE_NAME}`),
      )
      expect(write).toHaveBeenCalledTimes(1)
      for (const [payload] of write.mock.calls.slice(1)) {
        expect(payload.favoriteDeviceIds).not.toContain(DEVICE_ID)
      }
    })

    it('does not let the duplicate tile of the SAME device write twice in one tick', async () => {
      stubPreferences([OTHER_FAVOURITE_A])
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences').mockImplementation(
        () =>
          new Promise<UserPreferencesResponse>(() => {
          }),
      )

      renderDuplicateStars()
      await waitFor(() => expect(starFor(FAVOURITES_TILE_NAME)).toBeEnabled())
      expect(starFor(ROOM_TILE_NAME)).toBeEnabled()

      const favouritesTile = starFor(FAVOURITES_TILE_NAME)
      const roomTile = starFor(ROOM_TILE_NAME)
      await act(async () => {
        favouritesTile.click()
        roomTile.click()
      })

      expect(write).toHaveBeenCalledTimes(1)
      expect(write).toHaveBeenCalledWith({ favoriteDeviceIds: [OTHER_FAVOURITE_A, DEVICE_ID] })
      await waitFor(() => expect(starFor(FAVOURITES_TILE_NAME)).toBeDisabled())
      expect(starFor(ROOM_TILE_NAME)).toBeDisabled()
    })

    it('computes a later write from the SETTLED list, never from an unacknowledged one', async () => {
      let storedFavourites = [OTHER_FAVOURITE_A]
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(async () =>
        prefs([...storedFavourites]),
      )
      let settleWrite: (value: UserPreferencesResponse) => void = () => {}
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences').mockImplementation(
        () =>
          new Promise<UserPreferencesResponse>((resolve) => {
            settleWrite = resolve
          }),
      )
      const user = setupUser()

      renderTwoStars()
      await waitFor(() => expect(starFor(DEVICE_NAME)).toBeEnabled())

      await user.click(starFor(DEVICE_NAME))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))

      fireEvent.click(starFor(SECOND_DEVICE_NAME))
      expect(write).toHaveBeenCalledTimes(1)

      storedFavourites = [OTHER_FAVOURITE_A, DEVICE_ID]
      settleWrite(prefs([...storedFavourites]))
      await waitFor(() => expect(starFor(SECOND_DEVICE_NAME)).toBeEnabled())

      await user.click(starFor(SECOND_DEVICE_NAME))
      await waitFor(() => expect(write).toHaveBeenCalledTimes(2))

      expect(write.mock.calls[1][0]).toEqual({
        favoriteDeviceIds: [OTHER_FAVOURITE_A, DEVICE_ID, SECOND_DEVICE_ID],
      })
      expect(write.mock.calls[1][0].favoriteDeviceIds).toContain(DEVICE_ID)
    })
  })

  describe('never sends customProperties', () => {
    it('sends a payload whose only key is favoriteDeviceIds', async () => {
      const { write } = stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])
      const user = setupUser()

      renderStar()

      await user.click(await addStar())

      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      const payload = write.mock.calls[0][0]
      expect(Object.keys(payload)).toEqual(['favoriteDeviceIds'])
      expect('customProperties' in payload).toBe(false)
      expect(payload.customProperties).toBeUndefined()
    })

    it('reuses the existing preferences endpoint and cache — no other API call', async () => {
      const { read, write } = stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])
      const user = setupUser()

      renderStar()

      await user.click(await addStar())

      await waitFor(() => expect(write).toHaveBeenCalledTimes(1))
      expect(read).toHaveBeenCalled()
    })
  })

  describe('baseline guard', () => {
    it('emits no write while the favourites baseline is still loading', async () => {
      vi.spyOn(apiClient.users, 'getMyPreferences').mockImplementation(
        () => new Promise<UserPreferencesResponse>(() => {}),
      )
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences')

      renderStar()

      expect(star()).toBeDisabled()
      fireEvent.click(star())

      expect(write).not.toHaveBeenCalled()
    })

    it('emits no write when the preferences read fails', async () => {
      const read = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockRejectedValue(new Error('preferences read failed'))
      const write = vi.spyOn(apiClient.users, 'updateMyPreferences')

      renderStar()

      await waitFor(() => expect(read).toHaveBeenCalled())
      await waitFor(() => expect(star()).toBeDisabled())
      fireEvent.click(star())

      expect(write).not.toHaveBeenCalled()
    })

    it('names the state UNKNOWN rather than claiming the device is not a favourite', async () => {
      const read = vi
        .spyOn(apiClient.users, 'getMyPreferences')
        .mockRejectedValue(new Error('preferences read failed'))

      const client = createClient()
      render(
        <QueryClientProvider client={client}>
          <FavouriteStar deviceId={DEVICE_ID} deviceName={DEVICE_NAME} />
        </QueryClientProvider>,
      )

      await waitFor(() => expect(read).toHaveBeenCalled())
      const neutral = await screen.findByRole('button', {
        name: `Favourites unavailable: ${DEVICE_NAME}`,
      })
      expect(neutral).toBeDisabled()
      expect(screen.queryByRole('button', { name: /^Add to favourites/ })).toBeNull()
      expect(screen.queryByRole('button', { name: /^Remove from favourites/ })).toBeNull()

      read.mockResolvedValue(prefs([OTHER_FAVOURITE_A, DEVICE_ID]))
      await act(async () => {
        await client.refetchQueries()
      })
      await waitFor(() => expect(star()).toHaveAccessibleName(`Remove from favourites: ${DEVICE_NAME}`))
      expect(star()).toBeEnabled()
    })
  })

  describe('renders in Basic', () => {
    it('renders an operable star for a Basic-locked resident with the view mode on basic', async () => {
      stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])

      renderStar({ deviceName: DEVICE_NAME })

      expect(useViewModeStore.getState().mode).toBe('basic')
      const control = await screen.findByRole('button', {
        name: `Add to favourites: ${DEVICE_NAME}`,
      })
      await waitFor(() => expect(control).toBeEnabled())
    })

    it('is operable from the keyboard alone', async () => {
      const { write } = stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])
      const user = setupUser()

      renderStar()
      await waitFor(() => expect(star()).toBeEnabled())

      await user.tab()
      expect(star()).toHaveFocus()
      await user.keyboard('{Enter}')

      await waitFor(() =>
        expect(write).toHaveBeenCalledWith({
          favoriteDeviceIds: [OTHER_FAVOURITE_A, OTHER_FAVOURITE_B, DEVICE_ID],
        }),
      )
    })

    it('surfaces no technical field — no device id, no freshness token', async () => {
      stubPreferences([OTHER_FAVOURITE_A, OTHER_FAVOURITE_B])

      const { container } = renderStar({ deviceName: DEVICE_NAME })
      await waitFor(() => expect(star()).toBeEnabled())

      const markup = container.innerHTML
      expect(markup).not.toContain(DEVICE_ID)
      expect(markup).not.toContain(OTHER_FAVOURITE_A)
      for (const token of ['fresh', 'stale', 'unknown']) {
        expect(markup.toLowerCase()).not.toContain(token)
      }
      expect(star()).toHaveAccessibleName(`Add to favourites: ${DEVICE_NAME}`)
    })
  })
})
