import { describe, it, expect } from 'vitest'
import { hexToRgb, rgbToHex, hsToRgb, rgbToHs } from './colorSpaces'

describe('hexToRgb / rgbToHex', () => {
  it('round-trips a #rrggbb string through canonical sRGB components', () => {
    expect(hexToRgb('#80ff40')).toEqual({ red: 128, green: 255, blue: 64 })
    expect(rgbToHex({ red: 128, green: 255, blue: 64 })).toBe('#80ff40')
  })

  it('returns null for a string that is not six hex digits', () => {
    expect(hexToRgb('#fff')).toBeNull()
    expect(hexToRgb('rebeccapurple')).toBeNull()
  })

  it('clamps and zero-pads out-of-range channels', () => {
    expect(rgbToHex({ red: -5, green: 300, blue: 7 })).toBe('#00ff07')
  })
})

describe('hsToRgb', () => {
  it('converts a fully saturated hue to its pure sRGB primary', () => {
    expect(hsToRgb(0, 100)).toEqual({ red: 255, green: 0, blue: 0 })
    expect(hsToRgb(120, 100)).toEqual({ red: 0, green: 255, blue: 0 })
    expect(hsToRgb(240, 100)).toEqual({ red: 0, green: 0, blue: 255 })
  })

  it('converts a half-saturated hue to a pale colour, matching the plugin conversion exactly', () => {
    expect(hsToRgb(180, 50)).toEqual({ red: 128, green: 255, blue: 255 })
  })

  it('treats zero saturation as white at every hue', () => {
    expect(hsToRgb(0, 0)).toEqual({ red: 255, green: 255, blue: 255 })
    expect(hsToRgb(210, 0)).toEqual({ red: 255, green: 255, blue: 255 })
  })

  it('wraps a hue of 360 back onto 0', () => {
    expect(hsToRgb(360, 100)).toEqual(hsToRgb(0, 100))
  })
})

describe('rgbToHs', () => {
  it('recovers the hue and saturation of a pure primary', () => {
    expect(rgbToHs({ red: 255, green: 0, blue: 0 })).toEqual({ hue: 0, saturation: 100 })
    expect(rgbToHs({ red: 0, green: 255, blue: 0 })).toEqual({ hue: 120, saturation: 100 })
  })

  it('reports zero saturation for a neutral, so seeding the sliders from a white state is stable', () => {
    expect(rgbToHs({ red: 255, green: 255, blue: 255 })).toEqual({ hue: 0, saturation: 0 })
  })

  it('round-trips the pale cyan that hsToRgb produces', () => {
    expect(rgbToHs(hsToRgb(180, 50))).toEqual({ hue: 180, saturation: 50 })
  })
})
