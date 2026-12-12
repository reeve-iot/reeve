import { useEffect, useRef } from 'react'
import Box from '@mui/material/Box'
import type { SxProps, Theme } from '@mui/material/styles'
import { codecsFromSdp } from './cameraCodecs'
import { framesDecodedFrom, pairClassFromStats, routeFromStats, type CameraDiagnostics } from './cameraDiagnostics'
import type { CameraNegotiationFailure } from './useCameraMedia'

export interface CameraWebRtcVideoProps {
  signalUrl: string
  onFailed: (reason: CameraNegotiationFailure) => void
  deadlineMs?: number
  onPlaying: () => void
  onDiagnostics?: (patch: Partial<CameraDiagnostics>) => void
  hasFallback: boolean
  muted?: boolean
  sx?: SxProps<Theme>
}

const MEDIA_DEADLINE_MS = 20_000

const ICE_DROP_GRACE_MS = 8_000

const DECODE_CHECK_MS = 1_000

interface IceConfig {
  iceServers: RTCIceServer[]
  iceTransportPolicy?: RTCIceTransportPolicy
}

const NO_ICE: IceConfig = { iceServers: [] }

const isText = (value: unknown): value is string => typeof value === 'string' && value.length > 0

function isServer(value: unknown): value is RTCIceServer {
  if (typeof value !== 'object' || value === null) return false
  const { urls, username, credential } = value as Record<string, unknown>
  const urlsOk = isText(urls) || (Array.isArray(urls) && urls.length > 0 && urls.every(isText))
  return urlsOk
    && (username === undefined || typeof username === 'string')
    && (credential === undefined || typeof credential === 'string')
}

function iceConfigFrom(message: Record<string, unknown>): IceConfig {
  const { iceServers, iceTransportPolicy } = message
  if (!Array.isArray(iceServers) || iceServers.length === 0 || !iceServers.every(isServer)) return NO_ICE
  if (iceTransportPolicy !== 'all' && iceTransportPolicy !== 'relay') return NO_ICE
  return { iceServers, iceTransportPolicy }
}

function socketAddress(path: string): string {
  const url = new URL(path, window.location.href)
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:'
  return url.toString()
}

function parseSignalMessage(data: unknown): Record<string, unknown> | undefined {
  if (typeof data !== 'string') return undefined
  try {
    return JSON.parse(data) as Record<string, unknown>
  } catch {
    return undefined
  }
}

function candidateInitFrom(message: Record<string, unknown>): RTCIceCandidateInit | null {
  if (typeof message.candidate !== 'string') return null
  return {
    candidate: message.candidate,
    sdpMid: typeof message.sdpMid === 'string' ? message.sdpMid : undefined,
    sdpMLineIndex: typeof message.sdpMLineIndex === 'number' ? message.sdpMLineIndex : undefined,
  }
}

export function CameraWebRtcVideo({
  signalUrl,
  onFailed,
  onPlaying,
  onDiagnostics,
  hasFallback,
  deadlineMs = MEDIA_DEADLINE_MS,
  muted = true,
  sx,
}: CameraWebRtcVideoProps) {
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const giveUp = useRef<(reason: CameraNegotiationFailure) => void>(() => undefined)
  const startedPlaying = useRef<() => void>(() => undefined)
  const failedRef = useRef(onFailed)
  const playingRef = useRef(onPlaying)
  const diagnosticsRef = useRef(onDiagnostics)
  const fallbackRef = useRef(hasFallback)
  const deadlineRef = useRef(deadlineMs)
  useEffect(() => {
    failedRef.current = onFailed
    playingRef.current = onPlaying
    diagnosticsRef.current = onDiagnostics
    fallbackRef.current = hasFallback
    deadlineRef.current = deadlineMs
  }, [onFailed, onPlaying, onDiagnostics, hasFallback, deadlineMs])

  useEffect(() => {
    const video = videoRef.current
    let stopped = false
    let reported = false
    let peer: RTCPeerConnection | null = null
    let inbound: MediaStream | null = null
    let deadline: ReturnType<typeof setTimeout> | null = setTimeout(() => fail('silent'), deadlineRef.current)
    let dropped: ReturnType<typeof setTimeout> | null = null
    let decodeCheck: ReturnType<typeof setInterval> | null = null
    let played = false
    let configured = false
    let outcomeSent = false
    let iceConnected = false

    function fail(reason: CameraNegotiationFailure) {
      if (reported) return
      reported = true
      reportFailure()
      report({ phase: 'failed' })
      failedRef.current(played ? 'dropped' : reason)
      hangUp()
    }

    function reportFailure() {
      if (!configured || outcomeSent || played) return
      outcomeSent = true
      const result = fallbackRef.current ? 'fell-back' : 'no-fallback'
      send({ type: 'outcome', result, iceConnected })
    }

    function hangUp() {
      clearDeadline()
      clearDrop()
      clearDecodeCheck()
      socket.onmessage = null
      socket.onclose = null
      socket.onerror = null
      peer?.close()
      socket.close()
    }

    const report = (patch: Partial<CameraDiagnostics>) => {
      if (!stopped) diagnosticsRef.current?.(patch)
    }

    const describe = (sdp: string, via: string | null) => {
      try {
        report({ via, ...codecsFromSdp(sdp) })
      } catch {
        report({ via })
      }
    }

    const clearDeadline = () => {
      if (deadline) clearTimeout(deadline)
      deadline = null
    }

    const clearDrop = () => {
      if (dropped) clearTimeout(dropped)
      dropped = null
    }

    function clearDecodeCheck() {
      if (decodeCheck) clearInterval(decodeCheck)
      decodeCheck = null
    }

    const watchDecoder = (connection: RTCPeerConnection) => {
      if (decodeCheck || played) return
      let baseline: number | null = null
      const read = () => connection.getStats?.().then(framesDecodedFrom) ?? Promise.resolve(0)
      void read().then((frames) => { baseline = frames }).catch(() => undefined)
      const onFrames = (frames: number) => {
        if (reported || played || baseline === null || frames <= baseline) return
        clearDecodeCheck()
        if (!video?.paused) {
          startedPlaying.current()
          return
        }
        void Promise.resolve(video.play()).then(() => startedPlaying.current()).catch(() => undefined)
      }
      decodeCheck = setInterval(() => {
        void read().then(onFrames).catch(() => undefined)
      }, DECODE_CHECK_MS)
    }

    giveUp.current = fail
    startedPlaying.current = () => {
      if (reported) return
      played = true
      clearDeadline()
      clearDecodeCheck()
      if (configured && peer && !outcomeSent) {
        void peer.getStats?.().then((stats) => {
          const pair = pairClassFromStats(stats)
          if (pair && !outcomeSent) {
            outcomeSent = true
            send({ type: 'outcome', result: 'connected', pair })
          }
        }).catch(() => undefined)
      }
      report({ phase: 'playing' })
      playingRef.current()
    }
    report({
      transport: 'webrtc',
      phase: 'connecting',
      via: null,
      video: null,
      audio: null,
      candidateType: null,
      protocol: null,
    })
    const socket = new WebSocket(socketAddress(signalUrl))

    function send(message: object) {
      if (!stopped && socket.readyState === WebSocket.OPEN) socket.send(JSON.stringify(message))
    }

    const negotiate = async (ice: IceConfig) => {
      const connection = new RTCPeerConnection(ice)
      peer = connection

      connection.onicecandidate = (event) => {
        if (!event.candidate) return
        const { candidate, sdpMid, sdpMLineIndex } = event.candidate
        send({ type: 'candidate', candidate, sdpMid, sdpMLineIndex })
      }

      connection.ontrack = (event) => {
        if (!video) return

        const stream = inbound ?? new MediaStream()
        inbound = stream
        if (!stream.getTracks().includes(event.track)) stream.addTrack(event.track)
        if (video.srcObject !== stream) video.srcObject = stream
      }

      connection.oniceconnectionstatechange = () => {
        const state = connection.iceConnectionState
        if (state === 'failed' || state === 'closed') {
          fail('stated')
          return
        }

        if (state === 'disconnected') {
          clearDecodeCheck()
          if (!dropped) dropped = setTimeout(() => fail('stated'), ICE_DROP_GRACE_MS)
          return
        }

        if (state === 'connected' || state === 'completed') {
          iceConnected = true
          clearDrop()
          if (!played) report({ phase: 'connected' })
          watchDecoder(connection)
          void connection.getStats?.().then((stats) => report(routeFromStats(stats))).catch(() => undefined)
        }
      }

      connection.addTransceiver('video', { direction: 'recvonly' })
      connection.addTransceiver('audio', { direction: 'recvonly' })

      const offer = await connection.createOffer()
      await connection.setLocalDescription(offer)
      if (stopped) return
      send({ type: 'offer', sdp: offer.sdp })
    }

    const startNegotiation = (ice: IceConfig) => {
      configured = ice.iceServers.length > 0
      return negotiate(ice).catch(() => fail('stated'))
    }

    socket.onmessage = (event) => {
      const message = parseSignalMessage(event.data)
      if (message === undefined) return

      const sdp = typeof message.sdp === 'string' ? message.sdp : null
      switch (message.type) {
        case 'ice-servers':
          if (peer) return
          report({ phase: 'negotiating' })
          void startNegotiation(iceConfigFrom(message))
          return
        case 'answer':
          if (!sdp) return
          void peer?.setRemoteDescription({ type: 'answer', sdp }).catch(() => fail('stated'))
          describe(sdp, typeof message.via === 'string' ? message.via : null)
          return
        case 'candidate': {
          const candidate = candidateInitFrom(message)
          if (candidate) void peer?.addIceCandidate(candidate).catch(() => undefined)
          return
        }
        case 'end':
          fail('stated')
      }
    }

    socket.onclose = () => fail('stated')
    socket.onerror = () => fail('stated')

    return () => {
      stopped = true
      reported = true
      hangUp()

      if (video) video.srcObject = null
    }
  }, [signalUrl])


  useEffect(() => {
    const video = videoRef.current
    if (video) video.muted = muted
  }, [muted])

  return (
    <Box
      component="video"
      ref={videoRef}
      data-camera-webrtc={signalUrl}
      autoPlay
      muted
      playsInline
      onError={() => giveUp.current('stated')}
      onPlaying={() => startedPlaying.current()}
      sx={sx}
    />
  )
}
