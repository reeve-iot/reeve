import { describe, expect, it } from 'vitest'
import {
  CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID,
  CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID,
  MAX_COOLDOWN_SECONDS,
  MAX_PLATES,
  MAX_PLATE_LENGTH,
  PLATE_MATCH_MODES,
  cameraObjectDetectedConfigSchema,
  cameraPlateRecognizedConfigSchema,
  parsePlateLines,
  validateCooldownSeconds,
  validateMinConfidence,
  validatePlateList,
} from './cameraTriggerConfig'

const CAMERA_ID = '44444444-4444-4444-8444-444444444444'

describe('camera trigger config vocabulary', () => {
  it('offers exactly three match modes, in operator order', () => {
    expect(PLATE_MATCH_MODES.map((m) => m.value)).toEqual(['inList', 'notInList', 'any'])
    expect(PLATE_MATCH_MODES.map((m) => m.label)).toEqual([
      'One of the list',
      'Not in the list',
      'Any plate',
    ])
  })

  it('pins the two trigger type ids', () => {
    expect(CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID).toBe('CameraObjectDetected')
    expect(CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID).toBe('CameraPlateRecognized')
  })
})

describe('parsePlateLines', () => {
  it('trims each line and drops the blank ones', () => {
    expect(parsePlateLines('  AB 12345 \n\n\tCD-6789\n   \n')).toEqual(['AB 12345', 'CD-6789'])
  })

  it('returns an empty list for whitespace only', () => {
    expect(parsePlateLines('   \n \n')).toEqual([])
  })
})

describe('validatePlateList', () => {
  it('accepts letters, digits, spaces and hyphens', () => {
    expect(validatePlateList('AB 12345\ncd-6789', 'inList')).toBeNull()
  })

  it('requires at least one plate in the two list modes', () => {
    expect(validatePlateList('', 'inList')).toBe('Enter at least one plate, one per line.')
    expect(validatePlateList('   ', 'notInList')).toBe('Enter at least one plate, one per line.')
  })

  it('needs no list at all in "Any plate" mode', () => {
    expect(validatePlateList('', 'any')).toBeNull()
  })

  it('rejects a line with a character no registration number carries', () => {
    expect(validatePlateList('AB/12345', 'inList')).toBe(
      '"AB/12345" is not a plate: use letters, digits, spaces and hyphens only.',
    )
  })

  it('rejects an en-dash pasted out of a word processor', () => {
    expect(validatePlateList('WX–12345', 'inList')).toBe(
      '"WX–12345" is not a plate: use letters, digits, spaces and hyphens only.',
    )
  })

  it('accepts a line exactly at the cap', () => {
    expect(validatePlateList('A'.repeat(MAX_PLATE_LENGTH), 'inList')).toBeNull()
    expect(validatePlateList(Array.from({ length: MAX_PLATES }, (_, i) => `PL${i}`).join('\n'), 'inList'))
      .toBeNull()
  })

  it('rejects a line longer than the cap', () => {
    const tooLong = 'A'.repeat(MAX_PLATE_LENGTH + 1)
    expect(validatePlateList(tooLong, 'inList')).toBe(
      `"${tooLong}" is longer than ${MAX_PLATE_LENGTH} characters.`,
    )
  })

  it('rejects a list over the cap', () => {
    const list = Array.from({ length: MAX_PLATES + 1 }, (_, i) => `PL${i}`).join('\n')
    expect(validatePlateList(list, 'notInList')).toBe(`At most ${MAX_PLATES} plates.`)
  })
})

describe('validateMinConfidence', () => {
  it('accepts an empty field (no filter) and a value inside 0..1', () => {
    expect(validateMinConfidence(null)).toBeNull()
    expect(validateMinConfidence(0)).toBeNull()
    expect(validateMinConfidence(0.73)).toBeNull()
    expect(validateMinConfidence(1)).toBeNull()
  })

  it('rejects a percentage and a negative', () => {
    expect(validateMinConfidence(73)).toBe(
      'Confidence must be between 0 and 1 — the detector reports 0.73, not 73.',
    )
    expect(validateMinConfidence(-0.1)).toBe(
      'Confidence must be between 0 and 1 — the detector reports 0.73, not 73.',
    )
  })

  it('rejects a non-number', () => {
    expect(validateMinConfidence(Number.NaN)).toBe('Confidence must be a number between 0 and 1.')
  })
})

describe('validateCooldownSeconds', () => {
  it('accepts an empty field and a whole number of seconds', () => {
    expect(validateCooldownSeconds('')).toBeNull()
    expect(validateCooldownSeconds('0')).toBeNull()
    expect(validateCooldownSeconds('30')).toBeNull()
  })

  it('rejects a fraction, a negative and an over-long window', () => {
    expect(validateCooldownSeconds('1.5')).toBe('Minimum interval must be a whole number of seconds, 0 or more.')
    expect(validateCooldownSeconds('-1')).toBe('Minimum interval must be a whole number of seconds, 0 or more.')
    expect(validateCooldownSeconds('86401')).toBe('Minimum interval is at most 86400 seconds (24 h).')
  })
})

describe('the zod schemas the AutomationForm validates a saved config with', () => {
  it('accepts a minimal object-detected config and rejects a missing camera', () => {
    expect(cameraObjectDetectedConfigSchema.safeParse({ deviceId: CAMERA_ID }).success).toBe(true)
    const missing = cameraObjectDetectedConfigSchema.safeParse({ deviceId: '' })
    expect(missing.success).toBe(false)
    expect(missing.error?.issues[0]?.message).toBe('Camera is required')
  })

  it('rejects a camera id that is not a device id at all', () => {
    const notAnId = cameraObjectDetectedConfigSchema.safeParse({ deviceId: 'driveway' })
    expect(notAnId.success).toBe(false)
    expect(notAnId.error?.issues[0]?.message).toBe('Camera is required')
  })

  it('rejects a confidence outside 0..1 even when the field never rendered', () => {
    const result = cameraObjectDetectedConfigSchema.safeParse({ deviceId: CAMERA_ID, minConfidence: 73 })
    expect(result.success).toBe(false)
    expect(result.error?.issues[0]?.message).toBe(
      'Confidence must be between 0 and 1 — the detector reports 0.73, not 73.',
    )
  })

  it('rejects a list mode with no plates and accepts "any" with none', () => {
    const empty = cameraPlateRecognizedConfigSchema.safeParse({
      deviceId: CAMERA_ID,
      matchMode: 'inList',
    })
    expect(empty.success).toBe(false)
    expect(empty.error?.issues[0]?.message).toBe('Enter at least one plate, one per line.')

    expect(
      cameraPlateRecognizedConfigSchema.safeParse({ deviceId: CAMERA_ID, matchMode: 'any' }).success,
    ).toBe(true)
  })

  it('rejects an unknown match mode, with a plate list good enough to leave only the mode wrong', () => {
    expect(
      cameraPlateRecognizedConfigSchema.safeParse({
        deviceId: CAMERA_ID,
        matchMode: 'Whatever',
        plates: 'AB12345',
      }).success,
    ).toBe(false)
  })

  it('accepts each numeric bound exactly and refuses one step past it', () => {
    const saves = (config: Record<string, unknown>) =>
      cameraObjectDetectedConfigSchema.safeParse({ deviceId: CAMERA_ID, ...config }).success

    expect(saves({ minConfidence: 0 })).toBe(true)
    expect(saves({ minConfidence: -0.01 })).toBe(false)
    expect(saves({ minConfidence: 1 })).toBe(true)
    expect(saves({ cooldownSeconds: 0 })).toBe(true)
    expect(saves({ cooldownSeconds: -1 })).toBe(false)
    expect(saves({ cooldownSeconds: MAX_COOLDOWN_SECONDS })).toBe(true)
    expect(saves({ cooldownSeconds: MAX_COOLDOWN_SECONDS + 1 })).toBe(false)
  })
})
