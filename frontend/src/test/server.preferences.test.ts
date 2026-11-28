import { describe, expect, it } from 'vitest'
import { apiClient } from '../lib/api'

describe('default user-preferences MSW handler mirrors backend replace semantics', () => {
  const seed = () =>
    apiClient.users.updateMyPreferences({
      favoriteDeviceIds: [],
      customProperties: { viewMode: 'basic', 'onboarding.checklistDismissed': true },
    })

  it('REPLACES customProperties wholesale — a partial write drops sibling keys', async () => {
    await seed()

    const written = await apiClient.users.updateMyPreferences({
      favoriteDeviceIds: [],
      customProperties: { viewMode: 'advanced' },
    })

    expect(written.customProperties).toEqual({ viewMode: 'advanced' })
    expect('onboarding.checklistDismissed' in written.customProperties).toBe(false)

    const reread = await apiClient.users.getMyPreferences()
    expect(reread.customProperties).toEqual({ viewMode: 'advanced' })
  })

  it('leaves the stored customProperties untouched when the field is absent', async () => {
    await seed()

    const written = await apiClient.users.updateMyPreferences({ favoriteDeviceIds: [] })

    expect(written.customProperties).toEqual({
      viewMode: 'basic',
      'onboarding.checklistDismissed': true,
    })
  })

  it('replaces favoriteDeviceIds wholesale and de-duplicates', async () => {
    const a = '11111111-1111-1111-1111-111111111111'
    const b = '22222222-2222-2222-2222-222222222222'

    await apiClient.users.updateMyPreferences({ favoriteDeviceIds: [a, b] })
    const written = await apiClient.users.updateMyPreferences({ favoriteDeviceIds: [b, b] })

    expect(written.favoriteDeviceIds).toEqual([b])
  })

  it('rejects a body without favoriteDeviceIds with 400 instead of a silent 200', async () => {
    await seed()

    const response = await fetch('/api/users/me/preferences', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ customProperties: { viewMode: 'advanced' } }),
    })

    expect(response.status).toBe(400)
    expect(await response.json()).toEqual({
      errors: { FavoriteDeviceIds: ['The FavoriteDeviceIds field is required.'] },
    })

    const reread = await apiClient.users.getMyPreferences()
    expect(reread.customProperties).toEqual({
      viewMode: 'basic',
      'onboarding.checklistDismissed': true,
    })
  })
})
