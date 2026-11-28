import { useEffect, useRef } from 'react'
import Box from '@mui/material/Box'
import type { SxProps, Theme } from '@mui/material/styles'
import { codecsFromMimeType } from './cameraCodecs'
import type { CameraDiagnostics } from './cameraDiagnostics'
import type { CameraTransportFailure } from './useCameraMedia'

export interface CameraSocketVideoProps {
  socketUrl: string
  onFailed: (reason: CameraTransportFailure) => void
  onPlaying: () => void
  onDiagnostics?: (patch: Partial<CameraDiagnostics>) => void
  muted?: boolean
  sx?: SxProps<Theme>
}

const KEEP_BEHIND_SECONDS = 8

const TARGET_LATENCY_SECONDS = 0.8

const SEEK_THRESHOLD_SECONDS = 3

const DRIFT_THRESHOLD_SECONDS = 0.8

const CATCHUP_RATE = 1.08

const EDGE_CHECK_MS = 1_000

const MAX_QUEUED_BYTES = 16 * 1024 * 1024

function socketAddress(path: string): string {
  const url = new URL(path, window.location.href)
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:'
  return url.toString()
}

export function CameraSocketVideo({
  socketUrl,
  onFailed,
  onPlaying,
  onDiagnostics,
  muted = true,
  sx,
}: CameraSocketVideoProps) {
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const giveUp = useRef<(reason: CameraTransportFailure) => void>(() => undefined)
  const startedPlaying = useRef<() => void>(() => undefined)
  const failedRef = useRef(onFailed)
  const playingRef = useRef(onPlaying)
  const diagnosticsRef = useRef(onDiagnostics)
  useEffect(() => {
    failedRef.current = onFailed
    playingRef.current = onPlaying
    diagnosticsRef.current = onDiagnostics
  }, [onFailed, onPlaying, onDiagnostics])

  useEffect(() => {
    const video = videoRef.current
    if (!video) return

    let disposed = false
    const report = (patch: Partial<CameraDiagnostics>) => {
      if (!disposed) diagnosticsRef.current?.(patch)
    }

    const fail = (reason: CameraTransportFailure) => {
      if (disposed) return
      report({ phase: 'failed' })
      disposed = true
      failedRef.current(reason)
    }

    giveUp.current = fail
    startedPlaying.current = () => {
      if (disposed) return
      report({ phase: 'playing' })
      playingRef.current()
    }
    report({
      transport: 'fmp4',
      phase: 'connecting',
      via: null,
      video: null,
      audio: null,
      candidateType: null,
      protocol: null,
    })
    const onSourceBufferError = () => fail('unplayable')

    if (typeof MediaSource === 'undefined') {
      fail('unplayable')
      return
    }

    const mediaSource = new MediaSource()
    const objectUrl = URL.createObjectURL(mediaSource)
    const queue: ArrayBuffer[] = []
    let queued = 0
    let sourceBuffer: SourceBuffer | null = null
    let mimeTypes: string[] | null = null

    const trim = (from: number): boolean => {
      if (!sourceBuffer || sourceBuffer.updating) return false
      const buffered = sourceBuffer.buffered
      if (buffered.length === 0 || from <= buffered.start(0) + 0.5) return false
      sourceBuffer.remove(buffered.start(0), from)
      return true
    }

    const pump = () => {
      if (disposed || !sourceBuffer || sourceBuffer.updating || mediaSource.readyState !== 'open') return
      if (trim(video.currentTime - KEEP_BEHIND_SECONDS)) return

      const next = queue.shift()
      if (!next) return

      queued -= next.byteLength
      try {
        sourceBuffer.appendBuffer(next)
      } catch (error) {
        if ((error as DOMException)?.name === 'QuotaExceededError') {
          queue.unshift(next)
          queued += next.byteLength
          trim(video.currentTime - 1)
          return
        }
        fail('unplayable')
      }
    }

    const openSourceBuffer = () => {
      if (disposed || sourceBuffer || !mimeTypes || mediaSource.readyState !== 'open') return

      const usable = mimeTypes.find((candidate) => MediaSource.isTypeSupported(candidate))
      if (!usable) {
        fail('unplayable')
        return
      }

      try {
        sourceBuffer = mediaSource.addSourceBuffer(usable)
        sourceBuffer.mode = 'segments'
      } catch {
        fail('unplayable')
        return
      }

      sourceBuffer.addEventListener('updateend', pump)
      sourceBuffer.addEventListener('error', onSourceBufferError)
      pump()

      try {
        report({ phase: 'connected', ...codecsFromMimeType(usable) })
      } catch {
        report({ phase: 'connected' })
      }
    }

    mediaSource.addEventListener('sourceopen', openSourceBuffer)
    video.src = objectUrl

    const socket = new WebSocket(socketAddress(socketUrl))
    socket.binaryType = 'arraybuffer'

    socket.onmessage = (event: MessageEvent<string | ArrayBuffer>) => {
      if (typeof event.data === 'string') {
        try {
          const handshake = JSON.parse(event.data) as { mimeTypes?: unknown }
          if (!Array.isArray(handshake.mimeTypes) || handshake.mimeTypes.length === 0) {
            fail('unplayable')
            return
          }
          mimeTypes = handshake.mimeTypes as string[]
        } catch {
          fail('unplayable')
          return
        }
        openSourceBuffer()
        return
      }

      queued += event.data.byteLength
      if (queued > MAX_QUEUED_BYTES) {
        fail('transport')
        return
      }

      queue.push(event.data)
      pump()
    }

    const onSocketGone = () => fail('transport')
    socket.onclose = onSocketGone
    socket.onerror = onSocketGone

    const edge = setInterval(() => {
      if (disposed) return
      const buffered = video.buffered
      if (buffered.length === 0) return

      const newest = buffered.end(buffered.length - 1)
      const behind = newest - video.currentTime

      if (behind > SEEK_THRESHOLD_SECONDS) {
        video.currentTime = newest - TARGET_LATENCY_SECONDS
        video.playbackRate = 1
      } else if (behind > DRIFT_THRESHOLD_SECONDS) {
        video.playbackRate = CATCHUP_RATE
      } else if (video.playbackRate !== 1) {
        video.playbackRate = 1
      }

      if (video.paused) void Promise.resolve(video.play()).catch(() => undefined)
    }, EDGE_CHECK_MS)

    return () => {
      disposed = true
      clearInterval(edge)
      socket.onmessage = null
      socket.onclose = null
      socket.onerror = null
      if (socket.readyState === WebSocket.CONNECTING || socket.readyState === WebSocket.OPEN) {
        socket.close()
      }

      mediaSource.removeEventListener('sourceopen', openSourceBuffer)
      sourceBuffer?.removeEventListener('updateend', pump)
      sourceBuffer?.removeEventListener('error', onSourceBufferError)
      URL.revokeObjectURL(objectUrl)
      video.removeAttribute('src')
      video.load()
    }
  }, [socketUrl])


  useEffect(() => {
    const video = videoRef.current
    if (video) video.muted = muted
  }, [muted])

  return (
    <Box
      component="video"
      ref={videoRef}
      data-camera-socket={socketUrl}
      autoPlay
      muted
      playsInline
      onError={() => giveUp.current('unplayable')}
      onPlaying={() => startedPlaying.current()}
      sx={sx}
    />
  )
}
