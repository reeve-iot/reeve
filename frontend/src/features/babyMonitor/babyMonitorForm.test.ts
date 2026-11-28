import { describe, expect, it } from 'vitest'

import { babyMonitorSoundOverrideRequestSchema } from '../../contracts/babyMonitorContracts'
import { babyMonitorSoundOverrideSchema, type BabyMonitorProfile } from '../../contracts/generated/home'
import { emptyForm, formFromProfile, requestFromForm } from './babyMonitorForm'

const profile: BabyMonitorProfile = {
  id: '11111111-1111-4111-8111-111111111111',
  name: "Zosia's room",
  cameraDeviceId: '22222222-2222-4222-8222-222222222222',
  cameraName: 'Nursery',
  soundClasses: ['crying'],
  soundSensitivity: 'high',
  soundOverride: { count: 3, windowSeconds: 15, minConfidence: 0.7 },
  motionEnabled: false,
  motionMinSeconds: 30,
  quietMinutes: 5,
  reminderMinutes: 10,
  members: [{ userId: '33333333-3333-4333-8333-333333333333', displayName: 'Anna' }],
  version: 2,
  modelFindingCount: 0,
  updatedAtUtc: '2026-09-23T20:00:00Z',
}

describe('baby monitor form', () => {
  it('rejects sound overrides identity-less cameras cannot reach', () => {
    expect(babyMonitorSoundOverrideRequestSchema.safeParse({ count: 5, windowSeconds: 5, minConfidence: 0.5 }).success).toBe(false)
    expect(babyMonitorSoundOverrideRequestSchema.safeParse({ count: 3, windowSeconds: 5, minConfidence: 0.5 }).success).toBe(true)
    expect(babyMonitorSoundOverrideRequestSchema.safeParse({ count: 4, windowSeconds: 5, minConfidence: 0.5 }).success).toBe(false)
    const sixInTen = babyMonitorSoundOverrideRequestSchema.safeParse({ count: 6, windowSeconds: 10, minConfidence: 0.5 })
    expect(sixInTen.success).toBe(false)
    expect(sixInTen.error?.issues[0].path).toEqual(['count'])
    expect(sixInTen.error?.issues[0].message).toBe('At most 5 detections fit in 10 s')
    expect(babyMonitorSoundOverrideRequestSchema.safeParse({ count: 2, windowSeconds: 2, minConfidence: 0.5 }).success).toBe(false)
    expect(babyMonitorSoundOverrideRequestSchema.safeParse({ count: 5, windowSeconds: 10, minConfidence: 0.5 }).success).toBe(true)
  })

  it('accepts a list response with an old profile saved before the validation rule', () => {
    const oldProfile = { count: 5, windowSeconds: 5, minConfidence: 0.5 }
    expect(babyMonitorSoundOverrideSchema.safeParse(oldProfile).success).toBe(true)
    expect(babyMonitorSoundOverrideRequestSchema.safeParse(oldProfile).success).toBe(false)
  })

  it('round-trips a stored profile unchanged', () => {
    expect(requestFromForm(formFromProfile(profile))).toEqual({
      name: "Zosia's room",
      cameraDeviceId: profile.cameraDeviceId,
      soundClasses: ['crying'],
      soundSensitivity: 'high',
      soundOverride: { count: 3, windowSeconds: 15, minConfidence: 0.7 },
      motionEnabled: false,
      motionMinSeconds: 30,
      quietMinutes: 5,
      reminderMinutes: 10,
      memberUserIds: ['33333333-3333-4333-8333-333333333333'],
      expectedVersion: 2,
    })
  })

  it('sends no override and no reminder when they are switched off', () => {
    const form = { ...formFromProfile(profile), advanced: false, reminderEnabled: false }

    const request = requestFromForm(form)

    expect(request.soundOverride).toBeNull()
    expect(request.reminderMinutes).toBeNull()
  })

  it('starts a new profile with the creator as its only member', () => {
    expect(emptyForm('44444444-4444-4444-8444-444444444444').memberUserIds).toEqual([
      '44444444-4444-4444-8444-444444444444',
    ])
  })
})
