import { describe, expect, it } from 'vitest'
import { apiClient } from '../lib/api'

const a = '11111111-1111-1111-1111-111111111111'
const b = '22222222-2222-2222-2222-222222222222'

describe('default user-preferences MSW handlers mirror the backend', () => {
  const seed = () =>
    apiClient.users.updateMyPreferences({
      favoriteDeviceIds: [a],
      customProperties: { viewMode: 'basic', 'onboarding.checklistDismissed': true },
    })

  it('merges customProperties by key and leaves favourites alone when they are absent', async () => {
    await seed()

    await apiClient.users.updateMyPreferences({ customProperties: { viewMode: 'advanced' } })

    const reread = await apiClient.users.getMyPreferences()
    expect(reread.favoriteDeviceIds).toEqual([a])
    expect(reread.customProperties).toEqual({ viewMode: 'advanced', 'onboarding.checklistDismissed': true })
  })

  it('replaces favoriteDeviceIds wholesale and de-duplicates', async () => {
    await seed()

    const written = await apiClient.users.updateMyPreferences({ favoriteDeviceIds: [b, b] })

    expect(written.favoriteDeviceIds).toEqual([b])
  })

  it('adds and removes one favourite without touching the others', async () => {
    await seed()

    const added = await apiClient.users.addMyFavourite(b)
    const removed = await apiClient.users.removeMyFavourite(a)

    expect(added.favoriteDeviceIds).toEqual([a, b])
    expect(removed.favoriteDeviceIds).toEqual([b])
  })
})
