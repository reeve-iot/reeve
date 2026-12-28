import { describe, expect, it } from 'vitest'
import { deviceEventLogResponseSchema, deviceEventPayloadSchema } from './generated/devices'

describe('device event contract mirror', () => {
  it.each([
    [
      'DeviceEventPayload',
      deviceEventPayloadSchema,
      [
        'buttonIndex',
        'clickCount',
        'sceneId',
        'raw',
        'objectClass',
        'zone',
        'confidence',
        'chimeSound',
        'eventId',
        'plate',
        'plateScore',
        'soundClass',
        'steps',
      ],
    ],
    [
      'DeviceEventLogResponse',
      deviceEventLogResponseSchema,
      [
        'id',
        'deviceId',
        'eventType',
        'buttonIndex',
        'clickCount',
        'sceneId',
        'raw',
        'occurredAtUtc',
        'objectClass',
        'zone',
        'confidence',
        'chimeSound',
        'eventId',
        'plate',
        'plateScore',
        'soundClass',
        'steps',
      ],
    ],
  ] as const)('mirrors every %s member, and no invented ones', (_type, schema, members) => {
    expect(Object.keys(schema.shape).sort()).toEqual([...members].sort())
  })

  it('keeps a camera detection intact through the payload schema', () => {
    const parsed = deviceEventPayloadSchema.parse({
      buttonIndex: null,
      clickCount: null,
      sceneId: null,
      raw: null,
      objectClass: 'person',
      zone: 'driveway',
      confidence: 0.73,
      chimeSound: null,
      eventId: '1755000000.123456-abc123',
      plate: null,
      plateScore: null,
    })

    expect(parsed.objectClass).toBe('person')
    expect(parsed.zone).toBe('driveway')
    expect(parsed.confidence).toBe(0.73)
    expect(parsed.eventId).toBe('1755000000.123456-abc123')
  })

  it('keeps a heard sound apart from what was seen', () => {
    const parsed = deviceEventPayloadSchema.parse({
      buttonIndex: null,
      clickCount: null,
      sceneId: null,
      raw: null,
      objectClass: null,
      zone: null,
      confidence: null,
      chimeSound: null,
      eventId: null,
      plate: null,
      plateScore: null,
      soundClass: 'bark',
    })

    expect(parsed.soundClass).toBe('bark')
    expect(parsed.objectClass).toBeNull()
  })

  it('keeps a plate recognition intact through the history-row schema', () => {
    const parsed = deviceEventLogResponseSchema.parse({
      id: '11111111-1111-4111-8111-111111111111',
      deviceId: '44444444-4444-4444-8444-444444444444',
      eventType: 'camera.plateRecognized',
      buttonIndex: null,
      clickCount: null,
      sceneId: null,
      raw: null,
      occurredAtUtc: '2026-08-24T23:14:00Z',
      objectClass: 'car',
      zone: 'driveway',
      confidence: 0.81,
      chimeSound: null,
      eventId: '1755000000.123456-abc123',
      plate: 'AB12345',
      plateScore: 0.92,
      soundClass: null,
    })

    expect(parsed.eventType).toBe('camera.plateRecognized')
    expect(parsed.plate).toBe('AB12345')
    expect(parsed.plateScore).toBe(0.92)
  })

  it('drops a transcript a producer still sends', () => {
    const parsed = deviceEventPayloadSchema.parse({
      buttonIndex: null,
      clickCount: null,
      sceneId: null,
      raw: null,
      objectClass: null,
      zone: null,
      confidence: null,
      chimeSound: null,
      eventId: null,
      plate: null,
      plateScore: null,
      soundClass: 'speech',
      transcript: 'is anybody home',
    })

    expect(parsed.soundClass).toBe('speech')
    expect(Object.keys(parsed)).not.toContain('transcript')
  })
})
