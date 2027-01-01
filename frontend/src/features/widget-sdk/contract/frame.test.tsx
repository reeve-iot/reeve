import { describe, expectTypeOf, it } from 'vitest'
import type { DeviceValue, DeviceView } from './frame'

describe('the device view a widget receives', () => {
  it('has no value for a capability that has not reported', () => {
    expectTypeOf<DeviceView['values'][string]>().toEqualTypeOf<DeviceValue | undefined>()
  })
})
