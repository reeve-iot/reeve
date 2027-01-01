import { describe, expect, it } from 'vitest'
import type { Helper } from '../../../contracts/helperContracts'
import { canChangeHelper, deviceDecidingAccess, helperView } from './helperView'

const helper: Helper = {
  id: 'helper',
  type: 'Number',
  name: 'target',
  displayName: 'Target',
  valueJson: '21',
  configJson: '{}',
  attachedToLogicalDeviceId: null,
  createdAtUtc: '2026-05-21T10:00:00Z',
  updatedAtUtc: '2026-05-21T10:00:00Z',
}

const attached = { ...helper, attachedToLogicalDeviceId: 'device' }

describe('who may change a helper', () => {
  it.each([
    { manages: true, controls: false, subject: helper, device: false, reads: null, canChange: true },
    { manages: true, controls: true, subject: attached, device: false, reads: null, canChange: true },
    { manages: false, controls: false, subject: helper, device: true, reads: null, canChange: false },
    { manages: false, controls: false, subject: attached, device: true, reads: null, canChange: false },
    { manages: false, controls: true, subject: helper, device: false, reads: null, canChange: true },
    { manages: false, controls: true, subject: attached, device: false, reads: 'device', canChange: false },
    { manages: false, controls: true, subject: attached, device: true, reads: 'device', canChange: true },
  ])(
    'manages $manages, controls $controls, device allows $device',
    ({ manages, controls, subject, device, reads, canChange }) => {
      const access = { managesHelpers: manages, controlsDevices: controls }

      expect(deviceDecidingAccess(subject, access)).toBe(reads)
      expect(canChangeHelper(subject, access, device)).toBe(canChange)
    },
  )
})

describe('numeric settings of a helper', () => {
  const settingsOf = (configJson: string) => helperView({ ...helper, configJson }, true).settings

  it('takes the limits, step, unit and default increment', () => {
    expect(settingsOf('{"min":1,"max":9,"step":0.5,"unit":"°C","defaultIncrement":2,"wrapAround":true}')).toEqual({
      min: 1,
      max: 9,
      step: 0.5,
      unit: '°C',
      defaultIncrement: 2,
    })
  })

  it.each(['{}', '{"min":null,"max":null,"step":null,"unit":null}', 'not json'])('leaves %s empty', (configJson) => {
    expect(settingsOf(configJson)).toEqual({})
  })
})
