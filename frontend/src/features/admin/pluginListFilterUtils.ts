export type PluginListFilterValue = 'all' | 'verified'

export const PLUGIN_LIST_FILTER_DEFAULT: PluginListFilterValue = 'all'

export function pluginPassesFilter(
  entry: { verified?: boolean },
  filter: PluginListFilterValue,
): boolean {
  const verified = entry.verified ?? false
  switch (filter) {
    case 'verified':
      return verified
    case 'all':
    default:
      return true
  }
}
