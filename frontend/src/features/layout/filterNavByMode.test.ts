import { describe, expect, it } from 'vitest'
import type { PluginNavEntryResponse } from '../../contracts/generated/plugins'
import { navigationGroups } from './navConfig'
import { buildPluginNavGroup, filterNavByMode, PLUGIN_NAV_GROUP_LABEL } from './pluginNav'
import type { NavigationGroup } from './pluginNav'

function buildGroups(): NavigationGroup[] {
  return [
    {
      label: 'Home control',
      items: [
        { to: '/app', label: 'Start', icon: null, basicOnly: true, exact: true },
        { to: '/app/devices', label: 'Devices', icon: null, basicHidden: true },
      ],
    },
    {
      label: 'Advanced',
      items: [
        {
          to: '/app/logical-devices',
          label: 'Logical Devices',
          icon: null,
          basicHidden: true,
          advancedOnly: true,
        },
        {
          to: '/app/integrations',
          label: 'Integrations',
          icon: null,
          requiredPermissions: ['integrations.manage'],
          basicHidden: true,
          advancedOnly: true,
        },
      ],
    },
    {
      label: 'Dashboards',
      items: [{ to: '/app/dashboard', label: 'Dashboard', icon: null }],
    },
    {
      label: 'Basic only',
      items: [{ to: '/app/energy', label: 'Energy', icon: null, basicOnly: true }],
    },
  ]
}

describe('filterNavByMode — advanced', () => {
  it('Advanced drops every basicOnly item, keeps everything else, drops empty groups', () => {
    const groups = buildGroups()
    const result = filterNavByMode(groups, 'advanced')

    expect(result.map((g) => g.label)).toEqual(['Home control', 'Advanced', 'Dashboards'])
    expect(result.map((g) => g.items.map((i) => i.label))).toEqual([
      ['Devices'],
      ['Logical Devices', 'Integrations'],
      ['Dashboard'],
    ])

    for (const group of result) {
      expect(group.items.length, `group '${group.label}' would render an empty header`).toBeGreaterThan(0)
    }
    expect(new Set(result.map((g) => g.label)).size).toBe(result.length)

    const shippedBasicOnly = navigationGroups.flatMap((g) => g.items).filter((i) => i.basicOnly)
    expect(shippedBasicOnly.length, 'basicOnly items exist — an empty domain is a vacuous pass')
      .toBeGreaterThan(0)
    const shippedAdvanced = filterNavByMode(navigationGroups, 'advanced')
    const shippedAdvancedItems = new Set(shippedAdvanced.flatMap((g) => g.items))
    for (const item of shippedBasicOnly) {
      expect(shippedAdvancedItems.has(item), `'${item.label}' is basicOnly and must not reach Advanced`)
        .toBe(false)
    }
    const anyAdvancedItem = navigationGroups.flatMap((g) => g.items).find((i) => i.advancedOnly)
    expect(anyAdvancedItem && shippedAdvancedItems.has(anyAdvancedItem)).toBe(true)
    for (const group of shippedAdvanced) {
      expect(group.items.length, `shipped group '${group.label}' would render an empty header`).toBeGreaterThan(0)
    }
    const shippedLabels = shippedAdvanced.map((g) => g.label)
    expect(new Set(shippedLabels).size).toBe(shippedLabels.length)
  })

  it('does not mutate the input in advanced', () => {
    const groups = buildGroups()
    const before = groups.map((g) => g.items.length)
    filterNavByMode(groups, 'advanced')
    expect(groups.map((g) => g.items.length)).toEqual(before)
  })

  it('returns a non-mutating clone in advanced — mutating the result leaves the input intact', () => {
    const groups = buildGroups()
    const result = filterNavByMode(groups, 'advanced')
    expect(result).not.toBe(groups)
    expect(result[0].items).not.toBe(groups[0].items)
    result.pop()
    result[0].items.pop()
    expect(groups).toHaveLength(4)
    expect(groups[0].items).toHaveLength(2)
  })
})

describe('filterNavByMode — basic', () => {
  it('drops every basicHidden item regardless of advancedOnly', () => {
    const result = filterNavByMode(buildGroups(), 'basic')
    const labels = result.flatMap((g) => g.items.map((i) => i.label))
    expect(labels).not.toContain('Devices')
    expect(labels).not.toContain('Logical Devices')
    expect(labels).not.toContain('Integrations')
    expect(labels).toEqual(['Start', 'Dashboard', 'Energy'])
  })

  it('drops any group left empty after removing basicHidden items', () => {
    const result = filterNavByMode(buildGroups(), 'basic')
    expect(result.map((g) => g.label)).toEqual(['Home control', 'Dashboards', 'Basic only'])
  })

  it('does not mutate the input in basic', () => {
    const groups = buildGroups()
    const beforeGroups = groups.length
    const beforeItems = groups.map((g) => g.items.length)
    filterNavByMode(groups, 'basic')
    expect(groups).toHaveLength(beforeGroups)
    expect(groups.map((g) => g.items.length)).toEqual(beforeItems)
    expect(groups[1].items.map((i) => i.label)).toEqual(['Logical Devices', 'Integrations'])
  })
})

describe('filterNavByMode — plugin group never leaks into Basic', () => {
  const matterEntry: PluginNavEntryResponse = {
    instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    pluginTypeId: 'matter',
    label: 'Matter',
    viewId: 'status',
    icon: 'Hub',
  }

  it('stamps every buildPluginNavGroup item basicHidden:true and advancedOnly:true', () => {
    const group = buildPluginNavGroup([matterEntry], ['integrations.manage'])
    expect(group).not.toBeNull()
    for (const item of group!.items) {
      expect(item.basicHidden).toBe(true)
      expect(item.advancedOnly).toBe(true)
    }
  })

  it('drops the merged "Plugins" group in Basic for an integrations.manage user', () => {
    const pluginGroup = buildPluginNavGroup([matterEntry], ['integrations.manage'])!
    const merged: NavigationGroup[] = [
      { label: 'Home control', items: [{ to: '/app', label: 'Start', icon: null }] },
      pluginGroup,
    ]
    const basic = filterNavByMode(merged, 'basic')
    expect(basic.map((g) => g.label)).not.toContain(PLUGIN_NAV_GROUP_LABEL)
    const advanced = filterNavByMode(merged, 'advanced')
    expect(advanced.map((g) => g.label)).toContain(PLUGIN_NAV_GROUP_LABEL)
  })
})
