import type {
  MediaPlaneDeployment,
  MediaPlaneSwitchSet,
  UpdateMediaPlaneSwitchesRequest,
} from '../../../contracts/generated/plugins'

const BYTE_UNITS = ['B', 'KiB', 'MiB', 'GiB', 'TiB']

export const OUR_PATH_PREFIX = 'reeve-'

export function formatBytes(value: number): string {
  if (!Number.isFinite(value) || value <= 0) {
    return '0 B'
  }

  const exponent = Math.min(Math.floor(Math.log2(value) / 10), BYTE_UNITS.length - 1)
  const scaled = value / 1024 ** exponent
  return exponent === 0 ? `${Math.round(scaled)} B` : `${scaled.toFixed(1)} ${BYTE_UNITS[exponent]}`
}

export function isOurPath(path: string): boolean {
  return path.startsWith(OUR_PATH_PREFIX)
}

export type MediaPlaneSwitchName = 'webRtc' | 'fmp4' | 'transcoding' | 'forceTranscode'

export function toSwitchesRequest(
  switches: MediaPlaneSwitchSet,
  name: MediaPlaneSwitchName,
  next: boolean,
): UpdateMediaPlaneSwitchesRequest {
  return {
    webRtcEnabled: name === 'webRtc' ? next : switches.webRtc.declared,
    fmp4Enabled: name === 'fmp4' ? next : switches.fmp4.declared,
    transcodingEnabled: name === 'transcoding' ? next : switches.transcoding.declared,
    forceTranscodeEnabled: name === 'forceTranscode' ? next : switches.forceTranscode.declared,
  }
}

export function servedBy(name: MediaPlaneSwitchName, deployment: MediaPlaneDeployment): boolean {
  return name === 'webRtc' ? deployment.planeConfigured : deployment.remuxConfigured
}

export function formatShare(share: number | null): string {
  return share === null ? '–' : `${Math.round(share * 1000) / 10} %`
}
