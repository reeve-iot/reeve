import { describe, expect, it } from 'vitest'

import { canUseAdvanced } from '../viewMode/canUseAdvanced'
import { dashboardItem, navigationGroups } from './navConfig'
import { filterNavByMode } from './pluginNav'
import type { NavigationItem } from './pluginNav'

function itemAt(to: string): NavigationItem {
  const found = navigationGroups.flatMap((g) => g.items).find((i) => i.to === to)
  expect(found, `nav item '${to}' is missing from navConfig`).toBeDefined()
  return found!
}

function basicDestinations(): string[] {
  return [
    ...filterNavByMode(navigationGroups, 'basic').flatMap((g) => g.items.map((i) => i.to)),
    dashboardItem.to,
  ]
}

const ADVANCED_TARGETS: readonly string[] = [
  '/app/dashboard',
  '/app/devices',
  '/app/logical-devices',
  '/app/scenes',
  '/app/admin/household',
  '/app/automations',
  '/app/geofences',
  '/app/baby-monitor',
  '/app/workflows',
  '/app/utility/meters',
  '/app/utility/tariffs',
  '/app/blueprints',
  '/app/widgets',
  '/app/admin/plugins',
  '/app/admin/resource-indexes',
  '/app/admin/matter-bridge',
  '/app/admin/media-plane',
  '/app/admin/integrations/oidc',
  '/app/admin/integrations/secrets',
  '/app/admin/integrations/workload-orchestrator',
  '/app/admin/users',
  '/app/settings/tokens',
  '/app/settings/security',
  '/app/admin/egress',
  '/app/admin/home',
  '/app/admin/audit',
  '/app/system',
  '/app/admin/storage',
]

const ADVANCED_GROUP_LABELS: readonly string[] = [
  'Home control',
  'Energy',
  'Extensions',
  'Integrations',
  'Access',
  'System',
]

describe('navConfig — Devices is relocated in Basic', () => {
  it('flags the Devices item basicHidden but NEVER advancedOnly', () => {
    const devices = itemAt('/app/devices')
    expect(devices.basicHidden, 'Devices must be hidden in Basic now that the drawer controls devices').toBe(true)
    expect(devices.advancedOnly, 'Devices must never be advancedOnly — it is relocated, not Advanced-only').toBeFalsy()
  })

  it('drops /app/devices from the Basic nav', () => {
    expect(basicDestinations()).not.toContain('/app/devices')
  })

  it('does not gate the Advanced toggle on the relocated Devices item', () => {
    expect(canUseAdvanced(['devices.view'], navigationGroups, dashboardItem)).toBe(false)
    expect(canUseAdvanced(['devices.view', 'devices.control'], navigationGroups, dashboardItem)).toBe(false)
  })

  it('still gates the toggle for genuinely Advanced-only capabilities — the guard above is not vacuous', () => {
    expect(canUseAdvanced(['integrations.manage'], navigationGroups, dashboardItem)).toBe(true)
    expect(canUseAdvanced(['dashboards.edit'], navigationGroups, dashboardItem)).toBe(true)
  })
})

describe('navConfig — the rest of the Basic set stays reachable', () => {
  it('keeps Scenes, Automations and Dashboard unflagged', () => {
    for (const to of ['/app/scenes', '/app/automations']) {
      const item = itemAt(to)
      expect(item.basicHidden, `${to} must stay shown in Basic`).toBeFalsy()
      expect(item.advancedOnly, `${to} must never be advancedOnly`).toBeFalsy()
    }
    expect(dashboardItem.basicHidden).toBeFalsy()
    expect(dashboardItem.advancedOnly).toBeFalsy()

    expect(basicDestinations()).toEqual(expect.arrayContaining(['/app/scenes', '/app/automations']))
  })

  it('still hides the technical destinations in Basic — the guards are not vacuous', () => {
    const destinations = basicDestinations()
    expect(destinations).not.toContain('/app/logical-devices')
    expect(destinations).not.toContain('/app/admin/plugins')
    expect(filterNavByMode(navigationGroups, 'basic').map((g) => g.label)).toEqual([
      'Home control',
      'Energy',
    ])
  })

  it('leaves the ADVANCED nav untouched — Devices and Logical Devices both return', () => {
    const advanced = filterNavByMode(navigationGroups, 'advanced').flatMap((g) =>
      g.items.map((i) => i.to),
    )
    expect(advanced).toEqual(expect.arrayContaining(['/app/devices', '/app/logical-devices']))
  })

})

describe('navConfig — the Basic nav', () => {
  it('Basic destination set equals the expected set', () => {
    expect(new Set(basicDestinations())).toEqual(
      new Set([
        '/app',
        '/app/dashboard',
        '/app/scenes',
        '/app/automations',
        '/app/geofences',
        '/app/energy',
      ]),
    )
  })

  it("Basic group headings equal ['Home control', 'Energy']", () => {
    const basic = filterNavByMode(navigationGroups, 'basic')

    expect(basic.map((g) => g.label)).toEqual(['Home control', 'Energy'])

    expect(navigationGroups[0].label).toBe('Home control')
    expect(navigationGroups[0].items[0].label).toBe('Start')
    expect(basic[0].items[0].label).toBe('Start')
    expect(basic[0].items[0].to).toBe('/app')

    expect(basic[1].items.map((i) => i.to)).toEqual(['/app/energy'])
  })

  it('the Advanced nav keeps its destinations plus Secrets', () => {
    const advanced = filterNavByMode(navigationGroups, 'advanced')

    expect(new Set([...advanced.flatMap((g) => g.items.map((i) => i.to)), dashboardItem.to])).toEqual(
      new Set(ADVANCED_TARGETS),
    )
    expect(advanced.map((g) => g.label)).toEqual([...ADVANCED_GROUP_LABELS])

    expect(navigationGroups.flatMap((g) => g.items)).toHaveLength(ADVANCED_TARGETS.length + 2)
  })
})

describe('navConfig — a resident sees nothing that needs an operator permission', () => {
  const RESIDENT = ['rooms.view', 'devices.view', 'devices.control', 'scenes.control', 'utility.view']

  function advancedDestinationsFor(permissions: readonly string[]): string[] {
    return filterNavByMode(navigationGroups, 'advanced')
      .flatMap((g) => g.items)
      .filter((i) => !i.requiredPermissions?.length || i.requiredPermissions.some((p) => permissions.includes(p)))
      .map((i) => i.to)
  }

  it('opens Logical devices to devices.view while keeping the devices.manage operator', () => {
    expect(itemAt('/app/logical-devices').requiredPermissions).toEqual(['devices.view', 'devices.manage'])
  })

  it('keeps Blueprints out of a resident sidebar, install button and all', () => {
    expect(itemAt('/app/blueprints').requiredPermissions).toEqual(['blueprints.install'])
    expect(advancedDestinationsFor(RESIDENT)).not.toContain('/app/blueprints')
  })

  it('gives a resident no operator destination even with Advanced forced on', () => {
    const visible = advancedDestinationsFor(RESIDENT)

    for (const gated of [
      '/app/blueprints',
      '/app/widgets',
      '/app/workflows',
      '/app/admin/plugins',
      '/app/admin/users',
      '/app/admin/household',
    ]) {
      expect(visible, `${gated} must not reach a resident`).not.toContain(gated)
    }

    expect(visible).toEqual(
      expect.arrayContaining(['/app/devices', '/app/scenes', '/app/utility/meters', '/app/utility/tariffs']),
    )
  })

  it('no longer excludes a devices.view resident from the Logical devices destination', () => {
    expect(advancedDestinationsFor(RESIDENT)).toContain('/app/logical-devices')
    expect(itemAt('/app/logical-devices').requiredPermissions).toContain('devices.view')
    expect(itemAt('/app/logical-devices').basicHidden).toBe(true)
  })

  it('does not hand that resident the Advanced toggle', () => {
    expect(canUseAdvanced(['rooms.view', 'devices.view', 'devices.control'], navigationGroups, dashboardItem)).toBe(
      false,
    )
    expect(canUseAdvanced(['devices.manage'], navigationGroups, dashboardItem)).toBe(true)
  })

  it('leaves an operator holding devices.manage able to reach Logical Devices', () => {
    expect(advancedDestinationsFor(['devices.manage'])).toContain('/app/logical-devices')
  })

  it('gates the Geofences editor while leaving the resident Map open', () => {
    const editor = navigationGroups
      .flatMap((g) => g.items)
      .filter((i) => i.to === '/app/geofences' && i.label === 'Geofences')
    expect(editor).toHaveLength(1)
    expect(editor[0].requiredPermissions).toEqual(['geofences.view'])

    const map = navigationGroups
      .flatMap((g) => g.items)
      .filter((i) => i.to === '/app/geofences' && i.label === 'Map')
    expect(map).toHaveLength(1)
    expect(map[0].requiredPermissions ?? []).toEqual([])
    expect(map[0].basicOnly, 'the permission-less twin must be the Basic-only one').toBe(true)
  })

  it('keeps the Geofences editor out of an automations-only sidebar', () => {
    expect(advancedDestinationsFor(['automations.manage'])).not.toContain('/app/geofences')
    expect(advancedDestinationsFor(['geofences.view'])).toContain('/app/geofences')
    expect(advancedDestinationsFor(['geofences.manage'])).not.toContain('/app/geofences')
  })
})

describe('navConfig — the media plane joins Integrations', () => {
  it('puts Media Plane in the Integrations group behind cameras.media.view', () => {
    const integrations = navigationGroups.find((group) => group.label === 'Integrations')
    const item = integrations?.items.find((entry) => entry.label === 'Media plane')

    expect(item).toBeDefined()
    expect(item?.to).toBe('/app/admin/media-plane')
    expect(item?.requiredPermissions).toEqual(['cameras.media.view'])
    expect(item?.basicHidden).toBe(true)
    expect(item?.advancedOnly).toBe(true)
  })
})
