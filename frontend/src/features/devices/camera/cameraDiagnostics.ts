import type { CameraMedia } from './useCameraMedia'

export type CameraTransportKind = 'webrtc' | 'fmp4' | 'snapshot'

export type CameraMediaPhase = 'connecting' | 'negotiating' | 'connected' | 'playing' | 'failed'

export interface CameraDiagnostics {
  transport: CameraTransportKind
  phase: CameraMediaPhase
  via: string | null
  video: string | null
  audio: string | null
  candidateType: string | null
  protocol: string | null
}

export interface IceRoute {
  candidateType: string | null
  protocol: string | null
}

const NO_ROUTE: IceRoute = { candidateType: null, protocol: null }

function text(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null
}

function selectedPair(entries: Record<string, unknown>[]): Record<string, unknown> | null {
  const pairs = entries.filter((entry) => entry.type === 'candidate-pair')
  const chosen = entries
    .map((entry) => text(entry.selectedCandidatePairId))
    .find((id) => id !== null)

  return (
    pairs.find((pair) => chosen !== null && chosen !== undefined && pair.id === chosen)
    ?? pairs.find((pair) => pair.state === 'succeeded' && pair.selected === true)
    ?? pairs.find((pair) => pair.state === 'succeeded' && pair.nominated === true)
    ?? pairs.find((pair) => pair.state === 'succeeded')
    ?? null
  )
}

export function routeFromStats(report: RTCStatsReport | null | undefined): IceRoute {
  if (!report) return NO_ROUTE

  const entries: Record<string, unknown>[] = []
  report.forEach((entry) => entries.push(entry as Record<string, unknown>))

  const pair = selectedPair(entries)
  if (!pair) return NO_ROUTE

  const local = entries.find((entry) => entry.id === pair.localCandidateId)
  return {
    candidateType: text(local?.candidateType),
    protocol: text(local?.protocol) ?? text(pair.protocol),
  }
}

export type IcePairClass = 'lan' | 'public-port' | 'stun' | 'relay'

export function isPrivateAddress(address: string): boolean {
  const value = address.trim().toLowerCase().replace(/^\[|\]$/g, '').split('%')[0]
  if (value.endsWith('.local')) return true

  const mapped = /^::ffff:(\d+\.\d+\.\d+\.\d+)$/.exec(value)
  const v4 = /^(\d+)\.(\d+)\.(\d+)\.(\d+)$/.exec(mapped ? mapped[1] : value)
  if (v4) {
    const [a, b] = [Number(v4[1]), Number(v4[2])]
    return (
      a === 10
      || a === 127
      || (a === 169 && b === 254)
      || (a === 172 && b >= 16 && b <= 31)
      || (a === 192 && b === 168)
      || (a === 100 && b >= 64 && b <= 127)
    )
  }

  if (!value.includes(':')) return false
  if (value === '::1' || value === '::') return true
  const first = Number.parseInt(value.split(':')[0] || '0', 16)
  return (first >= 0xfc00 && first <= 0xfdff) || (first >= 0xfe80 && first <= 0xfebf)
}

export function pairClassFromStats(report: RTCStatsReport | null | undefined): IcePairClass | null {
  if (!report) return null

  const entries: Record<string, unknown>[] = []
  report.forEach((entry) => entries.push(entry as Record<string, unknown>))

  const pair = selectedPair(entries)
  if (!pair) return null

  const local = entries.find((entry) => entry.id === pair.localCandidateId)
  if (text(local?.candidateType) === 'relay') return 'relay'

  const remote = entries.find((entry) => entry.id === pair.remoteCandidateId)
  const address = text(remote?.address) ?? text(remote?.ip)
  if (!address) return 'stun'
  if (isPrivateAddress(address)) return 'lan'
  return text(remote?.candidateType) === 'host' ? 'public-port' : 'stun'
}

export function framesDecodedFrom(report: RTCStatsReport | null | undefined): number {
  if (!report) return 0

  let frames = 0
  report.forEach((entry) => {
    const { type, kind, mediaType, framesDecoded } = entry as Record<string, unknown>
    if (type !== 'inbound-rtp' || (kind ?? mediaType) !== 'video') return
    if (typeof framesDecoded === 'number' && framesDecoded > 0) frames += framesDecoded
  })
  return frames
}

export function transportOf(media: CameraMedia): CameraTransportKind | null {
  if (media.kind !== 'stream' && media.kind !== 'snapshot') return null
  if (media.kind === 'stream' && media.webRtcUrl) return 'webrtc'
  if (media.kind === 'stream' && media.socketUrl) return 'fmp4'
  return media.snapshotUrl ? 'snapshot' : null
}
