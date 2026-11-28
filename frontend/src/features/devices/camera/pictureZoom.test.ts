import { describe, expect, it } from 'vitest'
import { FIT, MAX_ZOOM, clampZoom, fitContent, panZoom, pinchZoom, type Zoom } from './pictureZoom'

const size = { width: 400, height: 300 }
const frame = { frame: size, content: size }
const wide = { frame: size, content: fitContent(size, { width: 1600, height: 900 }) }
const tall = { frame: size, content: fitContent(size, { width: 900, height: 1600 }) }

function edges(zoom: Zoom, view: typeof wide) {
  const left = ((view.frame.width - view.content.width) / 2) * zoom.scale + zoom.x
  const top = ((view.frame.height - view.content.height) / 2) * zoom.scale + zoom.y
  return { left, top, right: left + view.content.width * zoom.scale, bottom: top + view.content.height * zoom.scale }
}

describe('picture zoom', () => {
  it('zooms around the point between the fingers, keeping that point of the picture under them', () => {
    const mid = { x: 300, y: 100 }

    const zoom = pinchZoom({ zoom: FIT, mid, spread: 50 }, { mid, spread: 100 }, frame)

    expect((mid.x - zoom.x) / zoom.scale).toBeCloseTo(300)
    expect((mid.y - zoom.y) / zoom.scale).toBeCloseTo(100)
    expect(zoom.scale).toBe(2)
  })

  it('never zooms past the cap or below fit', () => {
    const mid = { x: 200, y: 150 }

    expect(pinchZoom({ zoom: FIT, mid, spread: 10 }, { mid, spread: 1000 }, frame).scale).toBe(MAX_ZOOM)
    const zoomed: Zoom = { scale: 2, x: -100, y: -100 }
    expect(pinchZoom({ zoom: zoomed, mid, spread: 100 }, { mid, spread: 1 }, frame)).toEqual(FIT)
  })

  it('pans with the finger but never lets an edge of the picture move inside the frame', () => {
    const zoomed: Zoom = { scale: 2, x: -200, y: -150 }
    const at = { x: 100, y: 100 }

    expect(panZoom({ zoom: zoomed, at }, { x: 150, y: 130 }, frame)).toEqual({ scale: 2, x: -150, y: -120 })
    expect(panZoom({ zoom: zoomed, at }, { x: 900, y: 900 }, frame)).toEqual({ scale: 2, x: 0, y: 0 })
    expect(panZoom({ zoom: zoomed, at }, { x: -900, y: -900 }, frame)).toEqual({ scale: 2, x: -400, y: -300 })
  })

  it('has nothing to pan at fit', () => {
    expect(panZoom({ zoom: FIT, at: { x: 0, y: 0 } }, { x: 80, y: 80 }, frame)).toEqual(FIT)
  })

  it('pulls a translation back inside a frame that shrank', () => {
    const narrow: Zoom = { scale: 2, x: -400, y: -300 }
    const small = { width: 200, height: 150 }

    expect(clampZoom(narrow, { frame: small, content: small })).toEqual({ scale: 2, x: -200, y: -150 })
  })

  it('keeps the edges of a wide picture at the frame, so the bars above and below never pan in', () => {
    const zoomed: Zoom = { scale: 2, x: -200, y: -150 }
    const at = { x: 100, y: 100 }

    for (const to of [{ x: 900, y: 900 }, { x: -900, y: -900 }, { x: 100, y: 100 }]) {
      const e = edges(panZoom({ zoom: zoomed, at }, to, wide), wide)
      expect(e.left).toBeLessThanOrEqual(0)
      expect(e.right).toBeGreaterThanOrEqual(size.width)
      expect(e.top).toBeLessThanOrEqual(0)
      expect(e.bottom).toBeGreaterThanOrEqual(size.height)
    }
    expect(edges(panZoom({ zoom: zoomed, at }, { x: 100, y: 900 }, wide), wide).top).toBeCloseTo(0)
  })

  it('keeps a tall picture at the frame vertically and centred horizontally while it is narrower than the frame', () => {
    const zoomed: Zoom = { scale: 2, x: -200, y: -150 }
    const at = { x: 100, y: 100 }

    const dragged = panZoom({ zoom: zoomed, at }, { x: 900, y: -900 }, tall)
    const e = edges(dragged, tall)

    expect(e.bottom).toBeGreaterThanOrEqual(size.height)
    expect(e.top).toBeLessThanOrEqual(0)
    expect(e.left + e.right).toBeCloseTo(size.width)
    expect(edges(panZoom({ zoom: zoomed, at }, { x: -900, y: -900 }, tall), tall).left).toBeCloseTo(e.left)
  })

  it('lets the picture grow wider than the frame before it can pan sideways', () => {
    const zoomed = clampZoom({ scale: 3, x: 0, y: 0 }, tall)

    const e = edges(zoomed, tall)

    expect(e.left).toBeLessThanOrEqual(0)
    expect(e.right).toBeGreaterThanOrEqual(size.width)
  })
})
