export type PluginMarketplaceSort = 'Installs' | 'Updated' | 'Name'

export type PluginAutoUpdateMode = 'None' | 'FollowLatestPatch' | 'FollowLatestMinor'

export interface PluginMarketplaceSearchParams {
  q?: string
  capability?: string[]
  author?: string
  sort?: PluginMarketplaceSort
  page?: number
  pageSize?: number
}
