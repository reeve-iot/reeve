import { describe, expect, it } from 'vitest'

import { isBasicHiddenRoute } from './basicRouteGuard'
import { navigationGroups } from './navConfig'
import type { NavigationGroup } from './pluginNav'

describe('isBasicHiddenRoute — against the real nav config', () => {
  it.each([
    ['/app/devices', true],
    ['/app/devices/2f9a1c44-0000-4000-8000-000000000001', true],
    ['/app/logical-devices', true],
    ['/app/admin/users', true],
    ['/app/admin/audit', true],
    ['/app/workflows', true],
    ['/app/utility/meters', true],
  ])('%s is hidden in Basic → %s', (path, expected) => {
    expect(isBasicHiddenRoute(path, navigationGroups)).toBe(expected)
  })

  it.each([
    ['/app', false],
    ['/app/dashboard', false],
    ['/app/scenes', false],
    ['/app/automations', false],
    ['/app/energy', false],
    ['/app/geofences', false],
  ])('%s survives the switch → %s', (path, expected) => {
    expect(isBasicHiddenRoute(path, navigationGroups)).toBe(expected)
  })

  it('a path carried by two items is visible when either of them is visible in Basic', () => {
    const both = navigationGroups
      .flatMap((group) => group.items)
      .filter((item) => item.to === '/app/geofences')
    expect(both.length, 'the tie this test exists for is gone — two items must share this path')
      .toBe(2)
    expect(both.some((item) => item.basicHidden), 'one of the pair must be the hidden Advanced item')
      .toBe(true)
    expect(both.findIndex((item) => item.basicHidden), 'the hidden item must be declared FIRST, or a first-match bug would pass here by luck')
      .toBe(0)

    expect(isBasicHiddenRoute('/app/geofences', navigationGroups)).toBe(false)
  })

  it('tells the Basic Automations list apart from the Advanced webhooks admin page under it', () => {
    expect(isBasicHiddenRoute('/app/automations', navigationGroups)).toBe(false)
    expect(isBasicHiddenRoute('/app/automations/webhooks', navigationGroups)).toBe(true)
  })

  it('classifies a route that only appears as a matchPaths entry', () => {
    expect(isBasicHiddenRoute('/app/admin/plugin-marketplace', navigationGroups)).toBe(true)
    expect(isBasicHiddenRoute('/app/admin/plugin-pools', navigationGroups)).toBe(true)
  })
})

describe('isBasicHiddenRoute — matching rule', () => {
  const groups: NavigationGroup[] = [
    {
      label: 'G',
      items: [
        { to: '/app/devices', label: 'Devices', icon: null, basicHidden: true },
        { to: '/app/scenes', label: 'Scenes', icon: null },
      ],
    },
  ]

  it('matches on equality and on a SEGMENT boundary, never on a bare string prefix', () => {
    expect(isBasicHiddenRoute('/app/devices', groups)).toBe(true)
    expect(isBasicHiddenRoute('/app/devices/abc', groups)).toBe(true)
    expect(isBasicHiddenRoute('/app/devices-report', groups)).toBe(false)
  })

  it('treats a route no item classifies as allowed', () => {
    expect(isBasicHiddenRoute('/app/settings/profile', groups)).toBe(false)
  })

  it('is false for an empty config rather than throwing', () => {
    expect(isBasicHiddenRoute('/app/devices', [])).toBe(false)
  })
})
