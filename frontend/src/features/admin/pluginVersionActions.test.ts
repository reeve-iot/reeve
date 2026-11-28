import { describe, expect, it } from 'vitest'
import {
  compareSemver,
  deriveVersionStatus,
  deriveVersionAction,
  filterReleasesByVersion,
  paginate,
} from './pluginVersionActions'
import type { PluginRepositoryRelease } from '../../contracts/generated/plugins'

function release(overrides: Partial<PluginRepositoryRelease> & { version: string }): PluginRepositoryRelease {
  return {
    id: `id-${overrides.version}`,
    repositoryId: 'repo-1',
    releasedAtUtc: '2026-01-01T00:00:00Z',
    manifestJson: '{}',
    assetDownloadUrl: 'https://example/asset',
    sha256: 'deadbeef',
    isYanked: false,
    createdAtUtc: '2026-01-01T00:00:00Z',
    ...overrides,
  }
}

describe('compareSemver', () => {
  it('orders by numeric segments, not string comparison (2.10.0 > 2.8.0)', () => {
    expect(compareSemver('2.10.0', '2.8.0')).toBeGreaterThan(0)
    expect(compareSemver('2.8.0', '2.10.0')).toBeLessThan(0)
  })

  it('returns 0 for equal versions', () => {
    expect(compareSemver('1.2.3', '1.2.3')).toBe(0)
  })

  it('compares major then minor then patch', () => {
    expect(compareSemver('2.0.0', '1.9.9')).toBeGreaterThan(0)
    expect(compareSemver('1.3.0', '1.2.9')).toBeGreaterThan(0)
    expect(compareSemver('1.2.4', '1.2.3')).toBeGreaterThan(0)
  })

  it('treats a missing segment as 0 (1.2 == 1.2.0)', () => {
    expect(compareSemver('1.2', '1.2.0')).toBe(0)
    expect(compareSemver('1.2.1', '1.2')).toBeGreaterThan(0)
  })

  it('ignores a leading v and build/prerelease suffixes for the numeric core', () => {
    expect(compareSemver('v2.10.0', '2.8.0')).toBeGreaterThan(0)
    expect(compareSemver('1.2.3-rc.1', '1.2.3')).toBe(0)
  })

  it('is a stable total order usable by Array.sort', () => {
    const sorted = ['2.8.0', '2.10.0', '2.9.1', '1.0.0'].sort((a, b) => compareSemver(b, a))
    expect(sorted).toEqual(['2.10.0', '2.9.1', '2.8.0', '1.0.0'])
  })

  it('does not throw on garbage/NaN input and coerces each garbage segment to 0', () => {
    expect(() => compareSemver('abc.def', '1.0.0')).not.toThrow()
    expect(compareSemver('abc.def', '1.0.0')).toBeLessThan(0)
    expect(() => compareSemver('1.0.0', 'abc')).not.toThrow()
    expect(compareSemver('1.0.0', 'abc')).toBeGreaterThan(0)
    expect(compareSemver('abc.def', '0.0.0')).toBe(0)
    expect(compareSemver('1.2.x', '1.2.0')).toBe(0)
  })
})

describe('deriveVersionStatus', () => {
  it('flags the installed version', () => {
    const s = deriveVersionStatus('2.0.0', '2.0.0', '2.1.0', false)
    expect(s.installed).toBe(true)
    expect(s.latest).toBe(false)
    expect(s.yanked).toBe(false)
  })

  it('flags the latest version', () => {
    const s = deriveVersionStatus('2.1.0', '2.0.0', '2.1.0', false)
    expect(s.latest).toBe(true)
    expect(s.installed).toBe(false)
  })

  it('flags yanked from the release flag', () => {
    const s = deriveVersionStatus('1.9.0', '2.0.0', '2.1.0', true)
    expect(s.yanked).toBe(true)
  })

  it('can be both installed and latest at once', () => {
    const s = deriveVersionStatus('2.1.0', '2.1.0', '2.1.0', false)
    expect(s.installed).toBe(true)
    expect(s.latest).toBe(true)
  })

  it('treats a null currentVersion as not-installed', () => {
    const s = deriveVersionStatus('2.0.0', null, '2.1.0', false)
    expect(s.installed).toBe(false)
  })
})

describe('deriveVersionAction', () => {
  it('installed → disabled with the "Installed" label', () => {
    const a = deriveVersionAction('2.0.0', '2.0.0')
    expect(a.kind).toBe('installed')
    expect(a.disabled).toBe(true)
    expect(a.label).toBe('Installed')
  })

  it('newer than current → "Update" (semver aware: 2.10.0 vs 2.8.0)', () => {
    const a = deriveVersionAction('2.10.0', '2.8.0')
    expect(a.kind).toBe('update')
    expect(a.disabled).toBe(false)
    expect(a.label).toBe('Update')
  })

  it('older than current → "Roll back" (rollback)', () => {
    const a = deriveVersionAction('2.8.0', '2.10.0')
    expect(a.kind).toBe('rollback')
    expect(a.disabled).toBe(false)
    expect(a.label).toBe('Roll back')
  })

  it('no current version → "Install"', () => {
    const a = deriveVersionAction('2.0.0', null)
    expect(a.kind).toBe('install')
    expect(a.disabled).toBe(false)
    expect(a.label).toBe('Install')
  })

  it('equal-but-not-installed edge (same string, unknown current) → "Install"', () => {
    const a = deriveVersionAction('2.0.0', '')
    expect(a.kind).toBe('install')
  })

  it('semver-equal but the STRING differs (prerelease vs installed) → "Reinstall"', () => {
    const a = deriveVersionAction('2.7.4-rc.1', '2.7.4')
    expect(a.kind).toBe('reinstall')
    expect(a.disabled).toBe(false)
    expect(a.label).toBe('Reinstall')
  })

  it('exact string match still wins over the reinstall case (disabled "Installed")', () => {
    const a = deriveVersionAction('2.7.4', '2.7.4')
    expect(a.kind).toBe('installed')
    expect(a.disabled).toBe(true)
    expect(a.label).toBe('Installed')
  })
})

describe('filterReleasesByVersion', () => {
  const releases = [
    release({ version: '2.10.0' }),
    release({ version: '2.8.1' }),
    release({ version: '1.0.0' }),
  ]

  it('returns all releases for an empty/whitespace query', () => {
    expect(filterReleasesByVersion(releases, '')).toHaveLength(3)
    expect(filterReleasesByVersion(releases, '   ')).toHaveLength(3)
  })

  it('filters by case-insensitive substring of the version', () => {
    expect(filterReleasesByVersion(releases, '2.8').map((r) => r.version)).toEqual(['2.8.1'])
  })

  it('matches a leading "v" typed by the operator against a bare version', () => {
    expect(filterReleasesByVersion(releases, '2.10').map((r) => r.version)).toEqual(['2.10.0'])
  })

  it('returns [] when nothing matches', () => {
    expect(filterReleasesByVersion(releases, '9.9.9')).toEqual([])
  })

  it('trims surrounding whitespace before matching', () => {
    expect(filterReleasesByVersion(releases, '  1.0  ').map((r) => r.version)).toEqual(['1.0.0'])
  })
})

describe('paginate', () => {
  const items = Array.from({ length: 23 }, (_, i) => i)

  it('slices the requested page', () => {
    expect(paginate(items, 0, 10)).toEqual(items.slice(0, 10))
    expect(paginate(items, 1, 10)).toEqual(items.slice(10, 20))
    expect(paginate(items, 2, 10)).toEqual([20, 21, 22])
  })

  it('returns [] for an out-of-range page', () => {
    expect(paginate(items, 99, 10)).toEqual([])
  })

  it('returns [] for a negative page', () => {
    expect(paginate(items, -1, 10)).toEqual([])
  })

  it('returns the whole list when pageSize exceeds length', () => {
    expect(paginate(items, 0, 100)).toEqual(items)
  })

  it('returns [] for a non-positive pageSize', () => {
    expect(paginate(items, 0, 0)).toEqual([])
  })
})
