import type { NavigationGroup } from './pluginNav'

export const BASIC_FALLBACK_PATH = '/app'

interface Candidate {
  path: string
  basicHidden: boolean
}

export function isBasicHiddenRoute(
  pathname: string,
  navGroups: readonly NavigationGroup[],
): boolean {
  const candidates: Candidate[] = []
  for (const group of navGroups) {
    for (const item of group.items) {
      const hidden = item.basicHidden === true
      candidates.push({ path: item.to, basicHidden: hidden })
      for (const extra of item.matchPaths ?? []) {
        candidates.push({ path: extra, basicHidden: hidden })
      }
    }
  }

  let bestLength = -1
  let hidden = false
  for (const candidate of candidates) {
    if (!matchesPrefix(pathname, candidate.path)) continue
    if (candidate.path.length > bestLength) {
      bestLength = candidate.path.length
      hidden = candidate.basicHidden
    } else if (candidate.path.length === bestLength) {
      hidden = hidden && candidate.basicHidden
    }
  }
  return bestLength >= 0 && hidden
}

function matchesPrefix(pathname: string, prefix: string): boolean {
  if (pathname === prefix) return true
  return pathname.startsWith(prefix) && pathname.charAt(prefix.length) === '/'
}
