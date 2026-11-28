import { describe, it, expect } from 'vitest'
import type { SceneResponse } from '../../../../contracts/generated/automations'
import { inferRoomScenes } from './roomScenes'

const scene = (p: { id: string; name: string; isEnabled?: boolean; deviceIds: string[] }): SceneResponse =>
  ({
    id: p.id,
    name: p.name,
    description: null,
    icon: null,
    color: null,
    isEnabled: p.isEnabled ?? true,
    lastActivatedAtUtc: '2026-06-19T00:00:00Z',
    actions: p.deviceIds.map((deviceId, i) => ({ id: `a${i}`, deviceId, deviceFriendlyName: null, capabilityKey: 'light.isOn', targetValueJson: 'true' })),
  } as unknown as SceneResponse)

describe('inferRoomScenes', () => {
  it('returns scenes whose actions target a device in the room', () => {
    const scenes = [
      scene({ id: 's1', name: 'Movie', deviceIds: ['d1', 'dX'] }),
      scene({ id: 's2', name: 'Garden', deviceIds: ['dY'] }),
    ]
    const result = inferRoomScenes(scenes, new Set(['d1', 'd2']))
    expect(result).toEqual([{ id: 's1', name: 'Movie', icon: null, color: null }])
  })

  it('excludes disabled scenes', () => {
    const scenes = [scene({ id: 's1', name: 'Off scene', isEnabled: false, deviceIds: ['d1'] })]
    expect(inferRoomScenes(scenes, new Set(['d1']))).toEqual([])
  })
})
