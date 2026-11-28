export interface Zoom {
  scale: number
  x: number
  y: number
}

export interface Size {
  width: number
  height: number
}

export interface Point {
  x: number
  y: number
}

export interface View {
  frame: Size
  content: Size
}

export const FIT: Zoom = { scale: 1, x: 0, y: 0 }
export const MAX_ZOOM = 4

export function fitContent(frame: Size, intrinsic: Size): Size {
  if (intrinsic.width <= 0 || intrinsic.height <= 0) return frame
  const factor = Math.min(frame.width / intrinsic.width, frame.height / intrinsic.height)
  return { width: intrinsic.width * factor, height: intrinsic.height * factor }
}

function clampAxis(translation: number, scale: number, frame: number, content: number): number {
  const offset = (frame - content) / 2
  if (content * scale < frame) return (frame - content * scale) / 2 - offset * scale
  return Math.min(-offset * scale, Math.max(frame - (offset + content) * scale, translation)) + 0
}

export function clampZoom(zoom: Zoom, view: View): Zoom {
  const scale = Math.min(MAX_ZOOM, Math.max(1, zoom.scale))
  if (scale === 1) return FIT
  return {
    scale,
    x: clampAxis(zoom.x, scale, view.frame.width, view.content.width),
    y: clampAxis(zoom.y, scale, view.frame.height, view.content.height),
  }
}

export function isFit(zoom: Zoom): boolean {
  return zoom.scale === 1
}

export function midpoint(a: Point, b: Point): Point {
  return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 }
}

export function distance(a: Point, b: Point): number {
  return Math.hypot(a.x - b.x, a.y - b.y)
}

export function pinchZoom(
  start: { zoom: Zoom; mid: Point; spread: number },
  now: { mid: Point; spread: number },
  view: View,
): Zoom {
  const scale = Math.min(MAX_ZOOM, Math.max(1, start.zoom.scale * (now.spread / start.spread)))
  const anchor = { x: (start.mid.x - start.zoom.x) / start.zoom.scale, y: (start.mid.y - start.zoom.y) / start.zoom.scale }
  return clampZoom({ scale, x: now.mid.x - anchor.x * scale, y: now.mid.y - anchor.y * scale }, view)
}

export function panZoom(start: { zoom: Zoom; at: Point }, now: Point, view: View): Zoom {
  if (isFit(start.zoom)) return FIT
  return clampZoom(
    { scale: start.zoom.scale, x: start.zoom.x + now.x - start.at.x, y: start.zoom.y + now.y - start.at.y },
    view,
  )
}

export function transformOf(zoom: Zoom): string {
  return isFit(zoom) ? '' : `translate(${zoom.x}px, ${zoom.y}px) scale(${zoom.scale})`
}
