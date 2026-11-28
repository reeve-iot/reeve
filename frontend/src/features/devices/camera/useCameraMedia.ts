import { useCallback, useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { ApiError } from '../../../lib/http'

export type CameraMediaKind = 'loading' | 'stream' | 'snapshot' | 'unavailable'

export type CameraTransportFailure = 'transport' | 'unplayable'

export type CameraNegotiationFailure = 'silent' | 'stated' | 'dropped'

export interface CameraMedia {
  kind: CameraMediaKind
  webRtcUrl: string | null
  socketUrl: string | null
  streamUrl: string | null
  snapshotUrl: string | null
  notice: string | null
  maxViewers: number | null
  webRtcDeadlineMs: number
  streamGeneration: number
  onMediaError: (reason?: CameraTransportFailure) => void
  onMediaPlaying: () => void
  onStillLoaded: () => void
  onWebRtcFailed: (reason?: CameraNegotiationFailure) => void
}

export function hasNoPicture(media: CameraMedia): boolean {
  if (media.kind === 'loading') return false
  return media.kind === 'unavailable' || (!media.webRtcUrl && !media.socketUrl && !media.snapshotUrl)
}

export interface CameraMediaOptions {
  stillsOnly?: boolean
}

const VIEWER_LIMIT_NOTICE = 'Too many people are watching this camera right now.'
const UNAVAILABLE_NOTICE = 'This camera is not available right now.'
const CONNECTION_LOST_NOTICE = 'The connection to this camera was lost. Reconnecting…'
const DIAGNOSIS_PROBE_TIMEOUT_MS = 10_000

function probeDeadline(): AbortSignal {
  const controller = new AbortController()
  setTimeout(() => controller.abort(new DOMException('The probe timed out.', 'TimeoutError')), DIAGNOSIS_PROBE_TIMEOUT_MS)
  return controller.signal
}
const MEDIA_PLANE_NOTICE =
  'This camera can only be watched through a media plane, which this installation has not set up.'
const MEDIA_PLANE_DISABLED_NOTICE =
  'This camera can only be watched through the media plane, and an administrator has switched its transports off.'
const NAMED_NOTICES: Record<string, string> = {
  MediaPlaneNotConfigured: MEDIA_PLANE_NOTICE,
  MediaPlaneTransportDisabled: MEDIA_PLANE_DISABLED_NOTICE,
}
const STILLS_ONLY_NOTICE = 'Live video is not working here, so this is showing still images.'
const NO_STILL_NOTICE = 'This camera has no still picture, only live video.'
const STILL_FAILED_NOTICE = 'This camera did not send a picture.'

type Degraded = {
  key: string
  kind: 'snapshot' | 'unavailable'
  notice: string
  frozen?: true
} | null

const WEBRTC_DEADLINE_MS = 20_000

const WEBRTC_RETRY_DEADLINE_MS = 8_000
const WEBRTC_ATTEMPTS = 2

const RECOVERY_BACKOFF_MS = [2_000, 5_000, 15_000, 30_000]

const COLD_RETRY_AFTER_FAILURES = RECOVERY_BACKOFF_MS.length + 1

const OUTAGE_STEP_MS = RECOVERY_BACKOFF_MS[RECOVERY_BACKOFF_MS.length - 1]
const COLD_RETRY_MS = 300_000

const ABANDON_AFTER_FAILURES = 8

const FRAME_DIAGNOSIS_FLOOR_MS = 30_000

type Pair = {
  url: string
  attempts: number
  held: boolean
  redials: number | null
  playingSince: number | null
  off: 'spent' | 'outage' | null
}

const pairOf = (current: Pair | null, url: string): Pair =>
  current?.url === url ? current : { url, attempts: 0, held: false, redials: null, playingSince: null, off: null }

const HELD_PICTURE_MS = 10_000

const countFor = (counter: { key: string; count: number }, key: string) =>
  counter.key === key ? counter.count : 0

const STREAM_INFO_RETRY_MS = 5_000

const TILE_STREAM_INFO_RETRY_MS = 60_000

export function useCameraMedia(deviceId: string, options?: CameraMediaOptions): CameraMedia {
  const stillsOnly = options?.stillsOnly ?? false
  const [degraded, setDegraded] = useState<Degraded>(null)
  const pairRef = useRef<Pair | null>(null)
  const [pairShown, setPairShown] = useState<Pair | null>(null)
  const writePair = useCallback((next: Pair) => {
    pairRef.current = next
    setPairShown(next)
  }, [])
  const [streamGeneration, setStreamGeneration] = useState(0)
  const restart = useRef<ReturnType<typeof setTimeout> | null>(null)
  const probing = useRef<string | null>(null)
  const diagnosedAt = useRef(0)

  const info = useQuery({
    queryKey: queryKeys.cameraStreamInfo(deviceId),
    queryFn: ({ signal }) => apiClient.devices.getCameraStreamInfo(deviceId, signal),
    retry: false,
    refetchInterval: (query) =>
      query.state.status === 'error' ? (stillsOnly ? TILE_STREAM_INFO_RETRY_MS : STREAM_INFO_RETRY_MS) : false,
  })

  const streamUrl = info.data?.mse ?? null
  const socketUrl = info.data?.socket ?? null
  const snapshotUrl = info.data?.snapshot ?? null
  const offeredWebRtc = info.data?.webRtc ?? null
  const streamKey = `${deviceId}|${stillsOnly}|${offeredWebRtc}|${socketUrl}|${streamUrl}|${snapshotUrl}`
  const pair = offeredWebRtc ? pairOf(pairShown, offeredWebRtc) : null
  const webRtcUrl = pair?.off ? null : offeredWebRtc
  const webRtcDeadlineMs = (pair?.attempts ?? 0) === 0 ? WEBRTC_DEADLINE_MS : WEBRTC_RETRY_DEADLINE_MS

  const verdict = degraded?.key === streamKey ? degraded : null

  const failures = useRef({ key: streamKey, count: 0 })
  const negotiations = useRef({ key: streamKey, count: 0 })
  const probes = useRef({ key: streamKey, count: 0 })

  const after = useCallback((ms: number, then: () => void) => {
    if (restart.current !== null) clearTimeout(restart.current)
    restart.current = setTimeout(() => {
      restart.current = null
      then()
    }, ms)
  }, [])

  const restartTransport = useCallback((failed: number) => {
    if (failed > RECOVERY_BACKOFF_MS.length) {
      setDegraded({
        key: streamKey,
        kind: snapshotUrl ? 'snapshot' : 'unavailable',
        notice: snapshotUrl ? STILLS_ONLY_NOTICE : UNAVAILABLE_NOTICE,
      })
      return
    }

    after(RECOVERY_BACKOFF_MS[failed - 1], () => setStreamGeneration((generation) => generation + 1))
  }, [streamKey, snapshotUrl, after])

  useEffect(() => () => {
    if (restart.current !== null) clearTimeout(restart.current)
    restart.current = null
  }, [deviceId, stillsOnly])

  const verdictKind = verdict?.kind ?? null
  const verdictFrozen = verdict?.frozen ?? false

  const onMediaError = useCallback((reason: CameraTransportFailure = 'transport') => {
    if (stillsOnly) {
      setDegraded({ key: streamKey, kind: 'unavailable', notice: STILL_FAILED_NOTICE })
      return
    }

    const standIn = offeredWebRtc ? pairOf(pairRef.current, offeredWebRtc) : null
    if (standIn?.off === 'outage' && verdictKind === null && socketUrl !== null) {
      after(OUTAGE_STEP_MS, () => {
        const now = pairOf(pairRef.current, standIn.url)
        if (now.off !== 'outage') return
        writePair({ ...now, off: null, redials: RECOVERY_BACKOFF_MS.length })
        setStreamGeneration((generation) => generation + 1)
      })
      return
    }

    if (probing.current === streamKey) return

    if (reason === 'unplayable' && socketUrl !== null) {
      setDegraded({
        key: streamKey,
        kind: snapshotUrl ? 'snapshot' : 'unavailable',
        notice: snapshotUrl ? STILLS_ONLY_NOTICE : UNAVAILABLE_NOTICE,
        frozen: true,
      })
      return
    }

    const fromTransport = verdictKind === null && socketUrl !== null
    if (fromTransport) {
      failures.current = { key: streamKey, count: countFor(failures.current, streamKey) + 1 }
    }
    const failed = countFor(failures.current, streamKey)

    if (fromTransport && failed >= ABANDON_AFTER_FAILURES) {
      setDegraded({
        key: streamKey,
        kind: snapshotUrl ? 'snapshot' : 'unavailable',
        notice: snapshotUrl ? STILLS_ONLY_NOTICE : UNAVAILABLE_NOTICE,
        frozen: true,
      })
      return
    }

    if (!streamUrl) {
      setDegraded({
        key: streamKey,
        kind: snapshotUrl ? 'snapshot' : 'unavailable',
        notice: snapshotUrl ? STILLS_ONLY_NOTICE : UNAVAILABLE_NOTICE,
      })
      return
    }
    if (!fromTransport && Date.now() - diagnosedAt.current < FRAME_DIAGNOSIS_FLOOR_MS) return
    diagnosedAt.current = Date.now()
    probing.current = streamKey

    void fetch(streamUrl, { method: 'HEAD', credentials: 'include', signal: probeDeadline() })
      .then(async (response) => {
        if (response.status === 429) {
          setDegraded({ key: streamKey, kind: snapshotUrl ? 'snapshot' : 'unavailable', notice: VIEWER_LIMIT_NOTICE })
          return
        }
        if (!response.ok) {
          setDegraded({ key: streamKey, kind: 'unavailable', notice: UNAVAILABLE_NOTICE })
          return
        }
        if (!fromTransport) return

        if (snapshotUrl && !(await fetch(snapshotUrl, {
          credentials: 'include',
          signal: probeDeadline(),
        })).ok) {
          setDegraded({ key: streamKey, kind: 'unavailable', notice: UNAVAILABLE_NOTICE })
          return
        }
        restartTransport(failed)
      })
      .catch(() => {
        if (fromTransport) setDegraded({ key: streamKey, kind: 'unavailable', notice: CONNECTION_LOST_NOTICE })
      })
      .finally(() => {
        probing.current = null
      })
  }, [stillsOnly, streamKey, streamUrl, snapshotUrl, socketUrl, verdictKind, restartTransport, offeredWebRtc, after, writePair])

  const onStillLoaded = useCallback(() => {
    if (!stillsOnly) return
    probes.current = { key: streamKey, count: 0 }
  }, [stillsOnly, streamKey])

  const onMediaPlaying = useCallback(() => {
    if (restart.current !== null) clearTimeout(restart.current)
    restart.current = null
    if (offeredWebRtc) {
      const current = pairOf(pairRef.current, offeredWebRtc)
      if (current.off === null) writePair({ ...current, attempts: 0, playingSince: current.playingSince ?? Date.now() })
      else if (current.off === 'outage') writePair({ ...current, off: null, held: false, redials: null })
    }
    failures.current = { key: streamKey, count: 0 }
    negotiations.current = { key: streamKey, count: 0 }
    probes.current = { key: streamKey, count: 0 }
  }, [streamKey, offeredWebRtc, writePair])

  const recoveryUrl = stillsOnly
    ? snapshotUrl
    : verdictKind === 'snapshot' ? (streamUrl ?? snapshotUrl) : (snapshotUrl ?? streamUrl)
  const slotProbe = verdictKind === 'snapshot' && streamUrl !== null
  useEffect(() => {
    if (verdictKind === null || verdictFrozen || !recoveryUrl) return

    let timer: ReturnType<typeof setTimeout>
    let cancelled = false
    const controller = new AbortController()

    const tick = () => {
      void fetch(recoveryUrl, {
        method: slotProbe ? 'HEAD' : 'GET',
        credentials: 'include',
        signal: controller.signal,
      })
        .then((response) => {
          if (cancelled) return
          if (response.ok) {
            if (!slotProbe) controller.abort()
            setDegraded(null)
          } else {
            schedule()
          }
        })
        .catch(() => {
          if (!cancelled) schedule()
        })
    }

    const schedule = () => {
      const ticks = countFor(probes.current, streamKey)
      const cold = stillsOnly
        ? ticks >= RECOVERY_BACKOFF_MS.length
        : countFor(failures.current, streamKey) >= COLD_RETRY_AFTER_FAILURES
      probes.current = { key: streamKey, count: ticks + 1 }
      const step = Math.min(ticks, RECOVERY_BACKOFF_MS.length - 1)
      timer = setTimeout(tick, cold ? COLD_RETRY_MS : RECOVERY_BACKOFF_MS[step])
    }

    schedule()

    return () => {
      cancelled = true
      clearTimeout(timer)
      controller.abort()
    }
  }, [verdictKind, verdictFrozen, recoveryUrl, streamUrl, slotProbe, stillsOnly, streamKey])

  const onWebRtcFailed = useCallback((reason: CameraNegotiationFailure = 'stated') => {
    if (!socketUrl || !offeredWebRtc) {
      const failed = countFor(negotiations.current, streamKey) + 1
      negotiations.current = { key: streamKey, count: failed }
      restartTransport(failed)
      return
    }

    const current = pairOf(pairRef.current, offeredWebRtc)
    if (reason === 'dropped' || current.redials !== null) {
      const heldNow = reason === 'dropped' && current.playingSince !== null
        && Date.now() - current.playingSince >= HELD_PICTURE_MS
      const held = current.held || heldNow
      const redials = (heldNow ? 0 : (current.redials ?? 0)) + 1
      writePair({ ...current, held, redials, playingSince: null })
      if (redials <= RECOVERY_BACKOFF_MS.length) {
        after(RECOVERY_BACKOFF_MS[redials - 1], () => setStreamGeneration((generation) => generation + 1))
        return
      }
      after(OUTAGE_STEP_MS, () => {
        const now = pairOf(pairRef.current, current.url)
        writePair({ ...now, redials: null, off: now.held ? 'outage' : 'spent' })
      })
      return
    }

    const spent = current.attempts + 1
    const again = reason === 'silent' && spent < WEBRTC_ATTEMPTS
    writePair({ ...current, attempts: reason === 'silent' ? spent : WEBRTC_ATTEMPTS, off: again ? null : 'spent' })
    if (again) setStreamGeneration((generation) => generation + 1)
  }, [socketUrl, offeredWebRtc, streamKey, restartTransport, after, writePair])

  if (info.isError) {
    const named =
      info.error instanceof ApiError ? NAMED_NOTICES[info.error.errorCode ?? ''] : undefined
    return {
      kind: 'unavailable',
      webRtcUrl: null,
      socketUrl: null,
      streamUrl: null,
      snapshotUrl: null,
      notice: named ?? UNAVAILABLE_NOTICE,
      maxViewers: null,
      webRtcDeadlineMs,
      streamGeneration,
      onMediaError,
      onMediaPlaying,
      onStillLoaded,
      onWebRtcFailed,
    }
  }

  if (info.isPending) {
    return { kind: 'loading', webRtcUrl: null, socketUrl: null, streamUrl: null, snapshotUrl: null, notice: null, maxViewers: null, webRtcDeadlineMs, streamGeneration, onMediaError, onMediaPlaying, onStillLoaded, onWebRtcFailed }
  }

  const maxViewers = info.data?.maxViewers ?? null

  if (verdict) {
    return {
      kind: verdict.kind,
      webRtcUrl: null,
      socketUrl: null,
      streamUrl: null,
      snapshotUrl: verdict.kind === 'snapshot' ? snapshotUrl : null,
      notice: verdict.notice,
      maxViewers,
      webRtcDeadlineMs,
      streamGeneration,
      onMediaError,
      onMediaPlaying,
      onStillLoaded,
      onWebRtcFailed,
    }
  }

  if (!stillsOnly && (webRtcUrl || socketUrl)) {
    return { kind: 'stream', webRtcUrl, socketUrl, streamUrl, snapshotUrl, notice: null, maxViewers, webRtcDeadlineMs, streamGeneration, onMediaError, onMediaPlaying, onStillLoaded, onWebRtcFailed }
  }

  if (snapshotUrl) {
    return { kind: 'snapshot', webRtcUrl: null, socketUrl: null, streamUrl: null, snapshotUrl, notice: null, maxViewers, webRtcDeadlineMs, streamGeneration, onMediaError, onMediaPlaying, onStillLoaded, onWebRtcFailed }
  }

  const nothing = stillsOnly && (offeredWebRtc || socketUrl) ? NO_STILL_NOTICE : UNAVAILABLE_NOTICE
  return { kind: 'unavailable', webRtcUrl: null, socketUrl: null, streamUrl: null, snapshotUrl: null, notice: nothing, maxViewers, webRtcDeadlineMs, streamGeneration, onMediaError, onMediaPlaying, onStillLoaded, onWebRtcFailed }
}
