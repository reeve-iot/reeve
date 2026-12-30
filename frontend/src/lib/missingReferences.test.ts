import { describe, expect, it } from 'vitest'
import { ApiError } from './apiErrors'
import { describeRemovedTargets, isRemovedTarget } from './missingReferences'

describe('describeRemovedTargets', () => {
  const removed = (...kinds: string[]) => describeRemovedTargets(kinds.map((kind, index) => ({ kind, targetId: String(index) })))

  it('names each kind of removed target once', () => {
    expect(removed('geofence')).toBe('1 removed geofence')
    expect(removed('helper', 'device', 'device')).toBe('2 removed devices and 1 removed helper')
    expect(removed('workflow', 'scene', 'device')).toBe('1 removed device, 1 removed scene and 1 removed workflow')
  })

  it('counts a target named in two places once', () => {
    expect(describeRemovedTargets([{ kind: 'scene', targetId: 's' }, { kind: 'scene', targetId: 's' }])).toBe('1 removed scene')
  })
})

describe('isRemovedTarget', () => {
  it.each([
    ['a device read that says the device is gone', new ApiError('Device not found', 404, 'device.not-found'), true],
    ['a helper read that says the helper is gone', new ApiError('Helper not found', 404, 'helper.not-found'), true],
    ['an older backend ProblemDetails 404 without a code', new ApiError('Not found', 404, undefined, { title: 'Device not found', status: 404 }), true],
    ['a proxy page 404', new ApiError('Request failed', 404, undefined, '<html>Not Found</html>'), false],
    ['a 404 with another code', new ApiError('Route not found', 404, 'route.not-found'), false],
    ['a refusal', new ApiError('Forbidden', 403), false],
    ['a server error', new ApiError('Server error', 500), false],
    ['a non-API error', new Error('offline'), false],
  ])('%s', (_name, error, expected) => {
    expect(isRemovedTarget(error)).toBe(expected)
  })
})
