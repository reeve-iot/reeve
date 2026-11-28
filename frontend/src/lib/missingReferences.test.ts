import { describe, expect, it } from 'vitest'
import { ApiError } from './apiErrors'
import { isRemovedTarget } from './missingReferences'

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
