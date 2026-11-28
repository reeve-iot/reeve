import type { BabyMonitorProfileRequest } from '../../contracts/babyMonitorContracts'
import type { BabyMonitorProfile, BabyMonitorSensitivity } from '../../contracts/generated/home'

export interface BabyMonitorFormState {
  name: string
  cameraDeviceId: string
  soundClasses: string[]
  soundSensitivity: BabyMonitorSensitivity
  advanced: boolean
  overrideCount: number
  overrideWindowSeconds: number
  overrideMinConfidence: number
  motionEnabled: boolean
  motionMinSeconds: number
  quietMinutes: number
  reminderEnabled: boolean
  reminderMinutes: number
  memberUserIds: string[]
  expectedVersion?: number
}

export const DEFAULT_MOTION_MIN_SECONDS = 25

export function emptyForm(creatorUserId: string): BabyMonitorFormState {
  return {
    name: '',
    cameraDeviceId: '',
    soundClasses: ['crying'],
    soundSensitivity: 'medium',
    advanced: false,
    overrideCount: 2,
    overrideWindowSeconds: 10,
    overrideMinConfidence: 0.6,
    motionEnabled: true,
    motionMinSeconds: DEFAULT_MOTION_MIN_SECONDS,
    quietMinutes: 3,
    reminderEnabled: false,
    reminderMinutes: 10,
    memberUserIds: [creatorUserId],
  }
}

export function formFromProfile(profile: BabyMonitorProfile): BabyMonitorFormState {
  return {
    name: profile.name,
    cameraDeviceId: profile.cameraDeviceId ?? '',
    soundClasses: profile.soundClasses,
    soundSensitivity: profile.soundSensitivity,
    advanced: profile.soundOverride !== null,
    overrideCount: profile.soundOverride?.count ?? 2,
    overrideWindowSeconds: profile.soundOverride?.windowSeconds ?? 10,
    overrideMinConfidence: profile.soundOverride?.minConfidence ?? 0.6,
    motionEnabled: profile.motionEnabled,
    motionMinSeconds: profile.motionMinSeconds,
    quietMinutes: profile.quietMinutes,
    reminderEnabled: profile.reminderMinutes !== null,
    reminderMinutes: profile.reminderMinutes ?? 10,
    memberUserIds: profile.members.map((member) => member.userId),
    expectedVersion: profile.version,
  }
}

export function requestFromForm(form: BabyMonitorFormState): BabyMonitorProfileRequest {
  return {
    name: form.name.trim(),
    cameraDeviceId: form.cameraDeviceId,
    soundClasses: form.soundClasses,
    soundSensitivity: form.soundSensitivity,
    soundOverride: form.advanced
      ? {
          count: form.overrideCount,
          windowSeconds: form.overrideWindowSeconds,
          minConfidence: form.overrideMinConfidence,
        }
      : null,
    motionEnabled: form.motionEnabled,
    motionMinSeconds: form.motionMinSeconds,
    quietMinutes: form.quietMinutes,
    reminderMinutes: form.reminderEnabled ? form.reminderMinutes : null,
    memberUserIds: form.memberUserIds,
    ...(form.expectedVersion === undefined ? {} : { expectedVersion: form.expectedVersion }),
  }
}

export function reactsToSomething(form: BabyMonitorFormState): boolean {
  return form.soundClasses.length > 0 || form.motionEnabled
}

export const COMMON_SOUND_CLASSES: readonly string[] = ['crying', 'scream', 'babbling']
