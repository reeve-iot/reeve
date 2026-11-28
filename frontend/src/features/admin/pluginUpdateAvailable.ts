import { compareSemver } from './pluginVersionActions'

export function isPluginUpdateAvailable(
  installedVersion: string | null | undefined,
  latestVersion: string | null | undefined,
): boolean {
  if (!installedVersion || !latestVersion) return false
  const core = compareSemver(latestVersion, installedVersion)
  if (core !== 0) return core > 0
  const installedPre = prereleaseOf(installedVersion)
  const latestPre = prereleaseOf(latestVersion)
  if (installedPre === null) return false
  if (latestPre === null) return true
  return comparePrerelease(latestPre, installedPre) > 0
}

function prereleaseOf(version: string): string[] | null {
  const withoutBuild = version.trim().split('+', 1)[0]
  const dash = withoutBuild.indexOf('-')
  return dash < 0 ? null : withoutBuild.slice(dash + 1).split('.')
}

function comparePrerelease(a: string[], b: string[]): number {
  const len = Math.min(a.length, b.length)
  for (let i = 0; i < len; i += 1) {
    const diff = compareIdentifier(a[i], b[i])
    if (diff !== 0) return diff
  }
  return a.length - b.length
}

function compareIdentifier(a: string, b: string): number {
  const numericA = /^\d+$/.test(a)
  const numericB = /^\d+$/.test(b)
  if (numericA && numericB) return Number(a) - Number(b)
  if (numericA) return -1
  if (numericB) return 1
  return a < b ? -1 : a > b ? 1 : 0
}
