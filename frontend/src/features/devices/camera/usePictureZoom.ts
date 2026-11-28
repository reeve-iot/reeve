import { useCallback, useEffect, useRef } from 'react'
import {
  FIT,
  clampZoom,
  distance,
  midpoint,
  panZoom,
  pinchZoom,
  transformOf,
  type Point,
  fitContent,
  type View,
  type Zoom,
} from './pictureZoom'

const DOUBLE_TAP_MS = 300
const TAP_SLOP_PX = 12
const DOUBLE_TAP_DISTANCE_PX = 48

type Gesture =
  | { kind: 'pan'; zoom: Zoom; at: Point }
  | { kind: 'pinch'; zoom: Zoom; mid: Point; spread: number }

export function usePictureZoom(enabled: boolean) {
  const frame = useRef<HTMLElement | null>(null)
  const picture = useRef<HTMLElement | null>(null)
  const zoom = useRef<Zoom>(FIT)

  const apply = useCallback((next: Zoom) => {
    zoom.current = next
    if (picture.current) picture.current.style.transform = transformOf(next)
  }, [])

  const layered = useRef(false)
  const layer = useCallback((on: boolean) => {
    layered.current = on
    if (picture.current) picture.current.style.willChange = on ? 'transform' : ''
  }, [])

  const pictureRef = useCallback(
    (element: HTMLElement | null) => {
      picture.current = element
      if (!element) return
      element.style.transform = transformOf(zoom.current)
      element.style.willChange = layered.current ? 'transform' : ''
    },
    [],
  )

  useEffect(() => {
    const element = frame.current
    if (!enabled || !element) return

    const pointers = new Map<number, Point>()
    let gesture: Gesture | null = null
    let tap: { at: number; point: Point } | null = null
    let lastTap: { at: number; point: Point } | null = null

    let rect = element.getBoundingClientRect()
    let view: View = { frame: { width: rect.width, height: rect.height }, content: { width: rect.width, height: rect.height } }
    const measure = () => {
      rect = element.getBoundingClientRect()
      const frameSize = { width: rect.width, height: rect.height }
      const media = picture.current?.querySelector<HTMLVideoElement | HTMLImageElement>('video, img')
      const intrinsic =
        media instanceof HTMLVideoElement
          ? { width: media.videoWidth, height: media.videoHeight }
          : { width: media?.naturalWidth ?? 0, height: media?.naturalHeight ?? 0 }
      view = { frame: frameSize, content: fitContent(frameSize, intrinsic) }
    }
    const pointOf = (event: PointerEvent): Point => ({ x: event.clientX - rect.left, y: event.clientY - rect.top })
    const beginGesture = () => {
      const points = [...pointers.values()]
      if (points.length === 1) {
        gesture = { kind: 'pan', zoom: zoom.current, at: points[0] }
      } else if (points.length === 2 && distance(points[0], points[1]) > 0) {
        gesture = { kind: 'pinch', zoom: zoom.current, mid: midpoint(points[0], points[1]), spread: distance(points[0], points[1]) }
      } else {
        gesture = null
      }
    }

    const onDown = (event: PointerEvent) => {
      if (!picture.current) return
      if (event.isPrimary) pointers.clear()
      if (pointers.size >= 2) return
      if (pointers.size === 0) {
        measure()
        layer(true)
      }
      const point = pointOf(event)
      pointers.set(event.pointerId, point)
      tap = pointers.size === 1 ? { at: Date.now(), point } : null
      beginGesture()
    }

    const onMove = (event: PointerEvent) => {
      if (!pointers.has(event.pointerId)) return
      const point = pointOf(event)
      pointers.set(event.pointerId, point)
      if (tap && distance(tap.point, point) > TAP_SLOP_PX) tap = null
      if (gesture?.kind === 'pinch' && pointers.size === 2) {
        const [a, b] = [...pointers.values()]
        apply(pinchZoom(gesture, { mid: midpoint(a, b), spread: distance(a, b) }, view))
      } else if (gesture?.kind === 'pan') {
        apply(panZoom(gesture, point, view))
      }
    }

    const onUp = (event: PointerEvent) => {
      if (!pointers.delete(event.pointerId)) return
      if (pointers.size === 0) layer(false)
      const wasTap = event.type === 'pointerup' && tap !== null && pointers.size === 0
      beginGesture()
      if (!wasTap || !tap) return
      const now = Date.now()
      if (lastTap && now - lastTap.at <= DOUBLE_TAP_MS && distance(lastTap.point, tap.point) <= DOUBLE_TAP_DISTANCE_PX) {
        lastTap = null
        apply(FIT)
      } else if (now - tap.at <= DOUBLE_TAP_MS) {
        lastTap = { at: now, point: tap.point }
      }
    }

    const onResize = () => {
      measure()
      apply(clampZoom(zoom.current, view))
    }

    element.style.touchAction = 'none'
    element.addEventListener('pointerdown', onDown)
    element.addEventListener('pointermove', onMove)
    element.addEventListener('pointerup', onUp)
    element.addEventListener('pointercancel', onUp)
    window.addEventListener('resize', onResize)
    const sizeEvents = ['loadedmetadata', 'resize', 'load']
    sizeEvents.forEach((name) => element.addEventListener(name, onResize, true))
    return () => {
      sizeEvents.forEach((name) => element.removeEventListener(name, onResize, true))
      layer(false)
      element.style.touchAction = ''
      element.removeEventListener('pointerdown', onDown)
      element.removeEventListener('pointermove', onMove)
      element.removeEventListener('pointerup', onUp)
      element.removeEventListener('pointercancel', onUp)
      window.removeEventListener('resize', onResize)
      apply(FIT)
    }
  }, [enabled, apply, layer])

  return { frameRef: frame, pictureRef }
}
