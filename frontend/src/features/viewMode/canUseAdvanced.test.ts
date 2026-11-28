import { describe, expect, it } from 'vitest'

import { ADVANCED_ONLY_INPAGE_PERMISSIONS, canUseAdvanced } from './canUseAdvanced'
import type { NavigationGroup, NavigationItem } from '../layout/pluginNav'

const item = (
  to: string,
  label: string,
  extra: Partial<NavigationItem> = {},
): NavigationItem => ({ to, label, icon: null, ...extra })

const shown = (to: string, label: string, requiredPermissions?: string[]): NavigationItem =>
  item(to, label, requiredPermissions ? { requiredPermissions } : {})

const advancedOnly = (
  to: string,
  label: string,
  requiredPermissions?: string[],
): NavigationItem =>
  item(to, label, {
    basicHidden: true,
    advancedOnly: true,
    ...(requiredPermissions ? { requiredPermissions } : {}),
  })

const relocated = (
  to: string,
  label: string,
  requiredPermissions: string[],
): NavigationItem => item(to, label, { basicHidden: true, requiredPermissions })

const dashboardItem: NavigationItem = shown('/app/dashboard', 'Dashboard', [
  'rooms.view',
  'devices.view',
])

const navGroupsDevicesShown = (): NavigationGroup[] => [
  {
    label: 'Home control',
    items: [
      shown('/app/devices', 'Devices', ['devices.view', 'devices.control']),
      advancedOnly('/app/logical-devices', 'Logical Devices'),
      shown('/app/scenes', 'Scenes', ['devices.view', 'devices.control']),
      advancedOnly('/app/admin/household', 'Household', ['rooms.manage', 'devices.manage']),
      shown('/app/automations', 'Automations', ['automations.manage', 'helpers.manage']),
      advancedOnly('/app/geofences', 'Geofences'),
      advancedOnly('/app/workflows', 'Workflows', ['automations.manage']),
    ],
  },
  {
    label: 'Energy',
    items: [
      advancedOnly('/app/utility/meters', 'Utility meters', ['utility.view']),
      advancedOnly('/app/utility/tariffs', 'Tariff plans', ['utility.view']),
    ],
  },
  {
    label: 'Extensions',
    items: [
      advancedOnly('/app/blueprints', 'Blueprints', ['blueprints.install']),
      advancedOnly('/app/widgets', 'Widgets', ['widgets.install']),
      advancedOnly('/app/admin/plugins', 'Plugins', ['integrations.manage']),
      advancedOnly('/app/admin/resource-indexes', 'Publisher indexes', ['integrations.manage']),
    ],
  },
  {
    label: 'Integrations',
    items: [
      advancedOnly('/app/admin/matter-bridge', 'Matter bridge', ['integrations.manage']),
      advancedOnly('/app/admin/integrations/oidc', 'OIDC', ['integrations.manage']),
      advancedOnly('/app/admin/integrations/workload-orchestrator', 'Workloads', [
        'integrations.manage',
      ]),
    ],
  },
  {
    label: 'Access',
    items: [
      advancedOnly('/app/admin/users', 'Users & roles', ['users.manage', 'roles.manage']),
      advancedOnly('/app/settings/tokens', 'API tokens'),
      advancedOnly('/app/settings/security', 'Security'),
      advancedOnly('/app/admin/egress', 'Network egress', ['egress.view']),
    ],
  },
  {
    label: 'System',
    items: [
      advancedOnly('/app/admin/home', 'Home settings', ['home.manage']),
      advancedOnly('/app/admin/audit', 'Audit log', ['audit.view']),
      advancedOnly('/app/system', 'System status', ['integrations.manage']),
      advancedOnly('/app/admin/storage', 'Object storage', ['home.manage']),
    ],
  },
]

const navGroupsDevicesRelocated = (): NavigationGroup[] => {
  const groups = navGroupsDevicesShown()
  return groups.map((group) =>
    group.label === 'Home control'
      ? {
          ...group,
          items: group.items.map((navItem) =>
            navItem.to === '/app/devices'
              ? relocated('/app/devices', 'Devices', ['devices.view', 'devices.control'])
              : navItem,
          ),
        }
      : group,
  )
}

const gate = (permissions: string[], groups: NavigationGroup[] = navGroupsDevicesShown()): boolean =>
  canUseAdvanced(permissions, groups, dashboardItem)

describe('ADVANCED_ONLY_INPAGE_PERMISSIONS (branch b)', () => {
  it('contains exactly the two in-page, nav-less dashboard-editing permissions', () => {
    expect([...ADVANCED_ONLY_INPAGE_PERMISSIONS]).toEqual([
      'dashboards.edit',
      'dashboards.manage',
    ])
  })
})

describe('canUseAdvanced — branch (a): permission-gated advancedOnly nav', () => {
  const qualifying: Array<[string, string]> = [
    ['integrations.manage', 'Plugins / Integrations'],
    ['automations.manage', 'Workflows'],
    ['utility.view', 'Utility meters / Tariff plans'],
    ['blueprints.install', 'Blueprints'],
    ['widgets.install', 'Widgets'],
    ['egress.view', 'Network egress'],
    ['rooms.manage', 'Household'],
    ['users.manage', 'Users & roles'],
    ['roles.manage', 'Users & roles'],
  ]

  it.each(qualifying)(
    'a user holding only %s qualifies via the %s item',
    (permission) => {
      expect(gate([permission])).toBe(true)
    },
  )

  it('a user holding none of the nav permissions does not qualify', () => {
    expect(gate([])).toBe(false)
  })
})

describe('canUseAdvanced — branch (b): in-page Advanced-only permissions', () => {
  it('a dashboards.edit-only user qualifies even though no nav item is advancedOnly for them', () => {
    expect(gate(['dashboards.edit'])).toBe(true)
  })

  it('a dashboards.manage-only user qualifies', () => {
    expect(gate(['dashboards.manage'])).toBe(true)
  })

  it('branch (b) qualifies with an empty nav config, proving it is nav-independent', () => {
    expect(canUseAdvanced(['dashboards.edit'], [], dashboardItem)).toBe(true)
  })
})

describe('canUseAdvanced — exclusion: relocated items never gate', () => {
  it('a devices.view-only resident does NOT qualify while Devices is shown', () => {
    expect(gate(['devices.view'], navGroupsDevicesShown())).toBe(false)
  })

  it('a devices.view-only resident does NOT qualify when Devices is basicHidden but relocated', () => {
    expect(gate(['devices.view'], navGroupsDevicesRelocated())).toBe(false)
  })

  it('a devices.view + devices.control resident does NOT qualify in either navigation layout', () => {
    expect(gate(['devices.view', 'devices.control'], navGroupsDevicesShown())).toBe(false)
    expect(gate(['devices.view', 'devices.control'], navGroupsDevicesRelocated())).toBe(false)
  })
})

describe('canUseAdvanced — exclusion: permission-less items never gate', () => {
  it('a holder of only Logical Devices / Geofences (permission-less) does NOT qualify', () => {
    const permissionLessOnly: NavigationGroup[] = [
      {
        label: 'Home control',
        items: [
          advancedOnly('/app/logical-devices', 'Logical Devices'),
          advancedOnly('/app/geofences', 'Geofences'),
        ],
      },
    ]
    expect(canUseAdvanced([], permissionLessOnly, dashboardItem)).toBe(false)
  })

  it('API Tokens / Security (permission-less) do NOT gate either', () => {
    const permissionLessOnly: NavigationGroup[] = [
      {
        label: 'Access',
        items: [
          advancedOnly('/app/settings/tokens', 'API tokens'),
          advancedOnly('/app/settings/security', 'Security'),
        ],
      },
    ]
    expect(canUseAdvanced([], permissionLessOnly, dashboardItem)).toBe(false)
  })

  it('an explicitly EMPTY requiredPermissions array does not gate', () => {
    const emptyPerms: NavigationGroup[] = [
      {
        label: 'Home control',
        items: [advancedOnly('/app/logical-devices', 'Logical Devices', [])],
      },
    ]
    expect(canUseAdvanced(['anything'], emptyPerms, dashboardItem)).toBe(false)
  })
})

describe('canUseAdvanced — the permission filter', () => {
  it('an advancedOnly item whose permission the user lacks does not gate', () => {
    const groups: NavigationGroup[] = [
      { label: 'Extensions', items: [advancedOnly('/app/widgets', 'Widgets', ['widgets.install'])] },
    ]
    expect(canUseAdvanced(['devices.view'], groups, dashboardItem)).toBe(false)
    expect(canUseAdvanced(['widgets.install'], groups, dashboardItem)).toBe(true)
  })

  it('honours requiredFeature: a feature-gated item does not gate while the feature is off', () => {
    const groups: NavigationGroup[] = [
      {
        label: 'Integrations',
        items: [
          item('/app/admin/matter-bridge', 'Matter bridge', {
            requiredPermissions: ['bridge.manage'],
            requiredFeature: 'matterBridge',
            basicHidden: true,
            advancedOnly: true,
          }),
        ],
      },
    ]
    expect(canUseAdvanced(['bridge.manage'], groups, dashboardItem)).toBe(false)
    expect(canUseAdvanced(['bridge.manage'], groups, dashboardItem, undefined)).toBe(false)
    expect(canUseAdvanced(['bridge.manage'], groups, dashboardItem, { matterBridge: true })).toBe(
      true,
    )
  })

  it('a basicHidden item that is NOT advancedOnly does not gate even when permission-gated', () => {
    const groups: NavigationGroup[] = [
      { label: 'Home control', items: [relocated('/app/devices', 'Devices', ['devices.view'])] },
    ]
    expect(canUseAdvanced(['devices.view'], groups, dashboardItem)).toBe(false)
  })
})

describe('canUseAdvanced — the dashboard item', () => {
  it('the shown dashboardItem never gates on its own', () => {
    expect(canUseAdvanced(['rooms.view', 'devices.view'], [], dashboardItem)).toBe(false)
  })

  it('but a permission-gated advancedOnly dashboardItem would gate (it is part of the nav config)', () => {
    const advancedDashboard = advancedOnly('/app/dashboard', 'Dashboard', ['dashboards.view'])
    expect(canUseAdvanced(['dashboards.view'], [], advancedDashboard)).toBe(true)
  })
})

describe('canUseAdvanced — purity + input contract', () => {
  it('never mutates the nav config it is given', () => {
    const groups = navGroupsDevicesShown()
    const snapshot = JSON.stringify(groups)
    canUseAdvanced(['integrations.manage'], groups, dashboardItem)
    canUseAdvanced(['devices.view'], groups, dashboardItem)
    expect(JSON.stringify(groups)).toBe(snapshot)
  })

  it('is false for the resident whose effective mode is anchored to basic', () => {
    expect(gate(['devices.view', 'devices.control', 'rooms.view'])).toBe(false)
  })
})
