import { describe, expect, it, vi } from 'vitest'

import type { CameraMedia } from './useCameraMedia'
import { pictureKeyOf, pictureStateOf } from './pictureState'

function verdict(overrides: Partial<CameraMedia> = {}): CameraMedia {
  return {
    kind: 'stream',
    webRtcUrl: null,
    socketUrl: '/ws',
    streamUrl: '/stream',
    snapshotUrl: '/still',
    notice: null,
    maxViewers: 3,
    webRtcDeadlineMs: 20_000,
    streamGeneration: 0,
    onMediaError: vi.fn(),
    onMediaPlaying: vi.fn(),
    onStillLoaded: vi.fn(),
    onWebRtcFailed: vi.fn(),
    ...overrides,
  }
}

const still = (overrides: Partial<CameraMedia> = {}) =>
  verdict({ kind: 'snapshot', socketUrl: null, streamUrl: null, ...overrides })

describe('pictureStateOf', () => {
  it('connects while the verdict loads and until the element shows something', () => {
    expect(pictureStateOf(verdict({ kind: 'loading', socketUrl: null, snapshotUrl: null }), null)).toBe('connecting')
    expect(pictureStateOf(verdict(), null)).toBe('connecting')
    expect(pictureStateOf(still(), null)).toBe('connecting')
  })

  it('is live once the element on screen has played or loaded a frame', () => {
    const live = verdict()
    expect(pictureStateOf(live, pictureKeyOf(live))).toBe('live')
    const polled = still()
    expect(pictureStateOf(polled, pictureKeyOf(polled))).toBe('live')
  })

  it('is live on the polled still while a later frame is loading, because the key is the still, not the frame', () => {
    const polled = still()
    const settled = pictureKeyOf(polled)
    expect(pictureStateOf(still({ notice: 'Too many people are watching this camera right now.' }), settled)).toBe('live')
  })

  it('starts again as connecting after a redial or a change of rung', () => {
    const played = pictureKeyOf(verdict({ streamGeneration: 0 }))
    expect(pictureStateOf(verdict({ streamGeneration: 1 }), played)).toBe('connecting')
    expect(pictureStateOf(still(), played)).toBe('connecting')
  })

  it('fails while the page holds its no-picture message, and recovers when the page does', () => {
    const none = verdict({ kind: 'unavailable', socketUrl: null, streamUrl: null, snapshotUrl: null, notice: 'This camera is not available right now.' })
    expect(pictureStateOf(none, null)).toBe('failed')
    const back = still()
    expect(pictureStateOf(back, pictureKeyOf(back))).toBe('live')
  })
})
