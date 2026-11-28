import type { PluginRepositoryRelease } from '../../contracts/generated/plugins'

export function compareSemver(a: string, b: string): number {
  const parse = (raw: string): number[] => {
    const core = raw.trim().replace(/^v/i, '').split(/[-+]/, 1)[0]
    return core.split('.').map((seg) => {
      const n = Number.parseInt(seg, 10)
      return Number.isNaN(n) ? 0 : n
    })
  }
  const pa = parse(a)
  const pb = parse(b)
  const len = Math.max(pa.length, pb.length)
  for (let i = 0; i < len; i += 1) {
    const diff = (pa[i] ?? 0) - (pb[i] ?? 0)
    if (diff !== 0) return diff
  }
  return 0
}

export interface VersionStatus {
  installed: boolean
  latest: boolean
  yanked: boolean
}

export function deriveVersionStatus(
  version: string,
  currentVersion: string | null | undefined,
  latestVersion: string | null | undefined,
  isYanked: boolean,
): VersionStatus {
  return {
    installed: Boolean(currentVersion) && version === currentVersion,
    latest: Boolean(latestVersion) && version === latestVersion,
    yanked: isYanked,
  }
}

export type VersionActionKind = 'installed' | 'update' | 'rollback' | 'install' | 'reinstall'

export interface VersionAction {
  kind: VersionActionKind
  label: string
  disabled: boolean
}

export function deriveVersionAction(
  version: string,
  currentVersion: string | null | undefined,
): VersionAction {
  if (!currentVersion) {
    return { kind: 'install', label: 'Install', disabled: false }
  }
  if (version === currentVersion) {
    return { kind: 'installed', label: 'Installed', disabled: true }
  }
  const cmp = compareSemver(version, currentVersion)
  if (cmp > 0) {
    return { kind: 'update', label: 'Update', disabled: false }
  }
  if (cmp < 0) {
    return { kind: 'rollback', label: 'Roll back', disabled: false }
  }
  return { kind: 'reinstall', label: 'Reinstall', disabled: false }
}

export function filterReleasesByVersion<T extends Pick<PluginRepositoryRelease, 'version'>>(
  releases: readonly T[],
  query: string,
): T[] {
  const needle = query.trim().toLowerCase()
  if (needle.length === 0) return releases.slice()
  return releases.filter((r) => r.version.toLowerCase().includes(needle))
}

export function paginate<T>(items: readonly T[], page: number, pageSize: number): T[] {
  if (pageSize <= 0 || page < 0) return []
  const start = page * pageSize
  return items.slice(start, start + pageSize)
}
