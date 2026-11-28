import { describe, expect, it } from 'vitest'

import { DeviceCategory } from '../devices/deviceCategory'
import { climateActivity } from './tileHeadline'
import { resolveTileTone } from './tileTone'

const off = { on: false, climate: null }
const on = { on: true, climate: null }

describe('resolveTileTone', () => {
  it('tells an on light, an on outlet, a heating and a cooling thermostat apart', () => {
    const tones = [
      resolveTileTone(DeviceCategory.Light, on),
      resolveTileTone(DeviceCategory.Outlet, on),
      resolveTileTone(DeviceCategory.Climate, { on: false, climate: 'heating' }),
      resolveTileTone(DeviceCategory.Climate, { on: false, climate: 'cooling' }),
    ]
    expect(new Set(tones).size).toBe(4)
  })

  it('leaves an off device and an idle or off thermostat neutral', () => {
    expect(resolveTileTone(DeviceCategory.Light, off)).toBeNull()
    expect(resolveTileTone(DeviceCategory.Switch, off)).toBeNull()
    expect(resolveTileTone(DeviceCategory.Climate, { on: false, climate: 'idle' })).toBeNull()
    expect(resolveTileTone(DeviceCategory.Climate, { on: false, climate: 'off' })).toBeNull()
  })

  it('leaves a category with no colour meaning neutral even when it reports on', () => {
    expect(resolveTileTone(DeviceCategory.Sensor, on)).toBeNull()
    expect(resolveTileTone(null, on)).toBeNull()
  })
})

describe('climateActivity', () => {
  const facts = (mode: string | null, runningState: string | null) => climateActivity({ mode, runningState })

  it('lets a reported running state decide, so a heat-mode thermostat that is idle is not heating', () => {
    expect(facts('heat', 'idle')).toBe('idle')
    expect(facts('heat', 'heat')).toBe('heating')
    expect(facts('auto', 'preheating')).toBe('heating')
    expect(facts('cool', 'cool')).toBe('cooling')
  })

  it('never works the activity out from the temperatures when no running state is reported', () => {
    expect(facts('heat', null)).toBeNull()
    expect(facts('cool', null)).toBeNull()
  })

  it('says off for a system that is off, whatever else it reports', () => {
    expect(facts('system_off', 'heat')).toBe('off')
  })

  it('declines to decide when nothing reported can say', () => {
    expect(facts('auto', null)).toBeNull()
    expect(facts(null, null)).toBeNull()
  })
})
