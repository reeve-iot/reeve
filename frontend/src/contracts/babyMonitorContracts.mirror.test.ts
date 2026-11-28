import { describe, expect, it } from 'vitest'

import { babyMonitorProfileRequestSchema } from './babyMonitorContracts'
import {
  babyMonitorCandidateSchema,
  babyMonitorLiveSessionSchema,
  babyMonitorProfileSchema,
} from './generated/home'

describe('baby monitor contract mirror', () => {
  it('parses a profile whose camera and its overrides are all absent', () => {
    const parsed = babyMonitorProfileSchema.parse({
      id: '11111111-1111-4111-8111-111111111111',
      name: 'Nursery',
      cameraDeviceId: null,
      cameraName: null,
      soundClasses: ['cry'],
      soundSensitivity: 'medium',
      soundOverride: null,
      motionEnabled: false,
      motionMinSeconds: 30,
      quietMinutes: 5,
      reminderMinutes: null,
      members: [
        { userId: '22222222-2222-4222-8222-222222222222', displayName: 'Ada' },
        { userId: '33333333-3333-4333-8333-333333333333', displayName: 'Bo' },
      ],
      version: 1,
      updatedAtUtc: '2026-09-23T12:00:00Z',
    })

    expect(parsed.cameraDeviceId).toBeNull()
    expect(parsed.cameraName).toBeNull()
    expect(parsed.soundOverride).toBeNull()
    expect(parsed.reminderMinutes).toBeNull()
    expect(parsed.members).toHaveLength(2)
    expect(parsed.members[1].displayName).toBe('Bo')
  })

  it('parses a fully populated profile', () => {
    const parsed = babyMonitorProfileSchema.parse({
      id: '11111111-1111-4111-8111-111111111111',
      name: 'Nursery',
      cameraDeviceId: '44444444-4444-4444-8444-444444444444',
      cameraName: 'Nursery camera',
      soundClasses: ['cry', 'speech'],
      soundSensitivity: 'high',
      soundOverride: { count: 3, windowSeconds: 60, minConfidence: 0.8 },
      motionEnabled: true,
      motionMinSeconds: 45,
      quietMinutes: 10,
      reminderMinutes: 15,
      members: [{ userId: '22222222-2222-4222-8222-222222222222', displayName: 'Ada' }],
      version: 4,
      updatedAtUtc: '2026-09-23T12:00:00Z',
    })

    expect(parsed.cameraDeviceId).toBe('44444444-4444-4444-8444-444444444444')
    expect(parsed.cameraName).toBe('Nursery camera')
    expect(parsed.soundOverride).toEqual({ count: 3, windowSeconds: 60, minConfidence: 0.8 })
    expect(parsed.reminderMinutes).toBe(15)
  })

  it('parses a candidate for each camera access level', () => {
    for (const cameraAccess of ['full', 'time-limited', 'none'] as const) {
      const parsed = babyMonitorCandidateSchema.parse({
        userId: '22222222-2222-4222-8222-222222222222',
        displayName: 'Ada',
        cameraAccess,
      })

      expect(parsed.cameraAccess).toBe(cameraAccess)
    }
  })

  it('rejects a candidate with a camera access value the backend never sends', () => {
    expect(() =>
      babyMonitorCandidateSchema.parse({
        userId: '22222222-2222-4222-8222-222222222222',
        displayName: 'Ada',
        cameraAccess: 'partial',
      }),
    ).toThrow()
  })

  it('accepts a profile list response containing old data before validation', () => {
    const oldProfile = babyMonitorProfileSchema.parse({
      id: '11111111-1111-4111-8111-111111111111',
      name: 'Nursery',
      cameraDeviceId: '44444444-4444-4444-8444-444444444444',
      cameraName: 'Nursery camera',
      soundClasses: ['cry'],
      soundSensitivity: 'high',
      soundOverride: { count: 5, windowSeconds: 5, minConfidence: 0.5 },
      motionEnabled: false,
      motionMinSeconds: 30,
      quietMinutes: 5,
      reminderMinutes: null,
      members: [],
      version: 1,
      updatedAtUtc: '2026-09-23T12:00:00Z',
    })

    expect(oldProfile.soundOverride).toEqual({ count: 5, windowSeconds: 5, minConfidence: 0.5 })
  })

  it('rejects the same old override in a request', () => {
    const request = {
      name: 'Nursery',
      cameraDeviceId: '44444444-4444-4444-8444-444444444444',
      soundClasses: ['cry'],
      soundSensitivity: 'high',
      soundOverride: { count: 5, windowSeconds: 5, minConfidence: 0.5 },
      motionEnabled: false,
      motionMinSeconds: 30,
      quietMinutes: 5,
      reminderMinutes: null,
      memberUserIds: [],
    }

    const result = babyMonitorProfileRequestSchema.safeParse(request)
    expect(result.success).toBe(false)
    if (!result.success) {
      const issue = result.error.issues.find((iss) => iss.path.join('.') === 'soundOverride.count')
      expect(issue).toBeDefined()
    }
  })

  it('parses a live session as the backend sends it', () => {
    const parsed = babyMonitorLiveSessionSchema.parse({
      sessionId: '11111111-1111-4111-8111-111111111111',
      userId: '22222222-2222-4222-8222-222222222222',
      userDisplayName: 'Ada',
      deviceTag: '3f2a',
    })

    expect(parsed.deviceTag).toBe('3f2a')
  })
})
