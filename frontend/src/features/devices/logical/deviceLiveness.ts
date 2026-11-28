import type { LogicalDevice } from '../../../contracts/generated/devices'

export type DeviceLiveness = 'Online' | 'Quiet' | 'Offline' | 'Unknown'

const LIVENESS_RANK: Record<DeviceLiveness, number> = {
  Online: 3,
  Quiet: 2,
  Offline: 1,
  Unknown: 0,
}

const TIE_BREAK_GAP_MS = 15 * 60_000

export function deviceLiveness(device: LogicalDevice): DeviceLiveness {
  if (device.sources.length === 0) return 'Unknown'
  if (device.sources.some((source) => source.health === 'Online')) return 'Online'
  if (device.sources.some((source) => source.health === 'Degraded')) return 'Quiet'
  return 'Offline'
}

export function lastHeardAt(device: LogicalDevice): string | null {
  let newest: string | null = null
  let newestMs = Number.NEGATIVE_INFINITY

  for (const source of device.sources) {
    const candidate = source.lastHeardAtUtc ?? source.lastSeenAtUtc
    const candidateMs = new Date(candidate).getTime()
    if (Number.isNaN(candidateMs)) continue

    if (candidateMs > newestMs) {
      newest = candidate
      newestMs = candidateMs
    }
  }

  return newest
}

export interface SourceAttribution {
  pluginName: string
  externalId: string
  extraSourceCount: number
}

export function sourceAttribution(device: LogicalDevice): SourceAttribution | null {
  if (device.sources.length === 0) return null

  const primary = [...device.sources].sort((a, b) => a.priority - b.priority)[0]

  return {
    pluginName: primary.pluginDisplayName ?? primary.pluginTypeId ?? 'unknown',
    externalId: primary.externalId,
    extraSourceCount: device.sources.length - 1,
  }
}

export function recommendedTarget(
  left: LogicalDevice,
  right: LogicalDevice,
  nowMs: number,
): 'left' | 'right' | null {
  const leftRank = LIVENESS_RANK[deviceLiveness(left)]
  const rightRank = LIVENESS_RANK[deviceLiveness(right)]

  if (leftRank !== rightRank) return leftRank > rightRank ? 'left' : 'right'

  const leftHeard = lastHeardAt(left)
  const rightHeard = lastHeardAt(right)
  if (leftHeard === null || rightHeard === null) return null

  const leftAge = nowMs - new Date(leftHeard).getTime()
  const rightAge = nowMs - new Date(rightHeard).getTime()
  if (Math.abs(leftAge - rightAge) <= TIE_BREAK_GAP_MS) return null

  return leftAge < rightAge ? 'left' : 'right'
}
