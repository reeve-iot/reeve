import { describe, expect, it } from 'vitest'
import type { PluginNavEntryResponse } from '../../contracts/generated/plugins'
import { buildPluginNavGroup, mergePluginNavGroup, PLUGIN_NAV_GROUP_LABEL } from './pluginNav'
import type { NavigationGroup } from './pluginNav'

const matterEntry: PluginNavEntryResponse = {
  instanceId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  pluginTypeId: 'matter',
  label: 'Matter',
  viewId: 'status',
  icon: 'Hub',
}

const withPerm = ['integrations.manage', 'devices.view']
const withoutPerm = ['devices.view']

const staticGroups: NavigationGroup[] = [
  { label: 'Home control', items: [{ to: '/app/devices', label: 'Devices', icon: null }] },
]

describe('buildPluginNavGroup', () => {
  it('maps each nav entry to the unified plugin-view route', () => {
    const group = buildPluginNavGroup([matterEntry], withPerm)
    expect(group).not.toBeNull()
    expect(group!.label).toBe(PLUGIN_NAV_GROUP_LABEL)
    expect(group!.items).toHaveLength(1)
    const item = group!.items[0]
    expect(item.to).toBe('/app/admin/plugins/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/view/status')
    expect(item.label).toBe('Matter')
    expect(buildPluginNavGroup([matterEntry], ['integrations.view'])!.items).toHaveLength(1)
    expect(item.matchPaths).toEqual([item.to])
    expect(item.icon).toBeTruthy()
  })

  it('returns null when there are no entries', () => {
    expect(buildPluginNavGroup([], withPerm)).toBeNull()
  })

  it('returns null when the user lacks integrations.manage (all items filtered out)', () => {
    expect(buildPluginNavGroup([matterEntry], withoutPerm)).toBeNull()
  })

  it('renders an item even when the entry omits an icon (generic fallback)', () => {
    const noIcon: PluginNavEntryResponse = {
      instanceId: matterEntry.instanceId,
      pluginTypeId: matterEntry.pluginTypeId,
      label: matterEntry.label,
      viewId: matterEntry.viewId,
    }
    const group = buildPluginNavGroup([noIcon], withPerm)
    expect(group!.items[0].icon).toBeTruthy()
  })

  it('preserves entry order', () => {
    const second: PluginNavEntryResponse = {
      instanceId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
      pluginTypeId: 'zigbee',
      label: 'Zigbee',
      viewId: 'overview',
    }
    const group = buildPluginNavGroup([matterEntry, second], withPerm)
    expect(group!.items.map((i) => i.label)).toEqual(['Matter', 'Zigbee'])
  })
})

describe('mergePluginNavGroup', () => {
  it('appends the plugin group AFTER the static groups when it has items', () => {
    const merged = mergePluginNavGroup(staticGroups, [matterEntry], withPerm)
    expect(merged).toHaveLength(staticGroups.length + 1)
    expect(merged[0].label).toBe('Home control')
    expect(merged[merged.length - 1].label).toBe(PLUGIN_NAV_GROUP_LABEL)
  })

  it('leaves the static groups untouched when there are no entries', () => {
    const merged = mergePluginNavGroup(staticGroups, [], withPerm)
    expect(merged).toEqual(staticGroups)
  })

  it('leaves the static groups untouched when the user lacks permission', () => {
    const merged = mergePluginNavGroup(staticGroups, [matterEntry], withoutPerm)
    expect(merged).toEqual(staticGroups)
  })

  it('does not mutate the input static groups array', () => {
    const before = staticGroups.length
    mergePluginNavGroup(staticGroups, [matterEntry], withPerm)
    expect(staticGroups).toHaveLength(before)
  })
})
