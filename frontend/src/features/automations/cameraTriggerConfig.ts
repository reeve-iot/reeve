import { z } from 'zod'

export const CAMERA_OBJECT_DETECTED_TRIGGER_TYPE_ID = 'CameraObjectDetected'
export const CAMERA_PLATE_RECOGNIZED_TRIGGER_TYPE_ID = 'CameraPlateRecognized'
export const CAMERA_SOUND_DETECTED_TRIGGER_TYPE_ID = 'CameraSoundDetected'
export const CAMERA_MOTION_TRIGGER_TYPE_ID = 'CameraMotion'

export const CAMERA_MOTION_EDGES = [
  { value: 'started', label: 'Motion started' },
  { value: 'stopped', label: 'Motion stopped' },
] as const

export type CameraMotionEdge = (typeof CAMERA_MOTION_EDGES)[number]['value']

export const PLATE_MATCH_MODES = [
  { value: 'inList', label: 'One of the list' },
  { value: 'notInList', label: 'Not in the list' },
  { value: 'any', label: 'Any plate' },
] as const

export type PlateMatchMode = (typeof PLATE_MATCH_MODES)[number]['value']

export const MAX_PLATES = 100

export const MAX_PLATE_LENGTH = 16
export const MAX_COOLDOWN_SECONDS = 86_400

const PLATE_CHARACTERS = /^[A-Za-z0-9 -]+$/
const CONFIDENCE_RANGE_MESSAGE = 'Confidence must be between 0 and 1 — the detector reports 0.73, not 73.'
const CONFIDENCE_TYPE_MESSAGE = 'Confidence must be a number between 0 and 1.'
const COOLDOWN_WHOLE_MESSAGE = 'Minimum interval must be a whole number of seconds, 0 or more.'
const COOLDOWN_MAX_MESSAGE = `Minimum interval is at most ${MAX_COOLDOWN_SECONDS} seconds (24 h).`

export function parsePlateLines(text: string): string[] {
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0)
}

export function validatePlateList(text: string, matchMode: PlateMatchMode): string | null {
  if (matchMode === 'any') return null

  const plates = parsePlateLines(text)
  if (plates.length === 0) return PLATES_REQUIRED_MESSAGE
  if (plates.length > MAX_PLATES) return `At most ${MAX_PLATES} plates.`

  for (const plate of plates) {
    if (!PLATE_CHARACTERS.test(plate)) {
      return `"${plate}" is not a plate: use letters, digits, spaces and hyphens only.`
    }
    if (plate.length > MAX_PLATE_LENGTH) {
      return `"${plate}" is longer than ${MAX_PLATE_LENGTH} characters.`
    }
  }

  return null
}

export function validateMinConfidence(value: number | null): string | null {
  if (value === null) return null
  if (!Number.isFinite(value)) return CONFIDENCE_TYPE_MESSAGE
  if (value < 0 || value > 1) return CONFIDENCE_RANGE_MESSAGE
  return null
}

export function validateCooldownSeconds(text: string): string | null {
  const trimmed = text.trim()
  if (trimmed === '') return null
  if (!/^\d+$/.test(trimmed)) return COOLDOWN_WHOLE_MESSAGE
  if (Number(trimmed) > MAX_COOLDOWN_SECONDS) {
    return COOLDOWN_MAX_MESSAGE
  }
  return null
}

export const CAMERA_REQUIRED_MESSAGE = 'Camera is required'
export const PLATES_REQUIRED_MESSAGE = 'Enter at least one plate, one per line.'

export const CAMERA_MESSAGES_WITHOUT_FIELD: ReadonlySet<string> = new Set([
  CAMERA_REQUIRED_MESSAGE,
  PLATES_REQUIRED_MESSAGE,
])

const cameraIdSchema = z.string().trim().min(1, CAMERA_REQUIRED_MESSAGE).refine(
  (value) => z.uuid().safeParse(value).success,
  { message: CAMERA_REQUIRED_MESSAGE },
)

const cooldownSecondsSchema = z
  .number({ error: COOLDOWN_WHOLE_MESSAGE })
  .int(COOLDOWN_WHOLE_MESSAGE)
  .min(0, COOLDOWN_WHOLE_MESSAGE)
  .max(MAX_COOLDOWN_SECONDS, COOLDOWN_MAX_MESSAGE)
  .optional()

export const cameraObjectDetectedConfigSchema = z.object({
  deviceId: cameraIdSchema,
  objectClass: z.string().trim().optional(),
  zone: z.string().trim().optional(),
  minConfidence: z
    .number({ error: CONFIDENCE_TYPE_MESSAGE })
    .min(0, CONFIDENCE_RANGE_MESSAGE)
    .max(1, CONFIDENCE_RANGE_MESSAGE)
    .optional(),
  cooldownSeconds: cooldownSecondsSchema,
}).passthrough()

export const cameraPlateRecognizedConfigSchema = z.object({
  deviceId: cameraIdSchema,
  matchMode: z.enum(PLATE_MATCH_MODES.map((mode) => mode.value) as [PlateMatchMode, ...PlateMatchMode[]]),
  plates: z.string().optional(),
}).passthrough().superRefine((value, context) => {
  const message = validatePlateList(value.plates ?? '', value.matchMode)
  if (message) {
    context.addIssue({ code: 'custom', message })
  }
})

export const cameraSoundDetectedConfigSchema = z.object({
  deviceId: cameraIdSchema,
  soundClass: z.string().trim().optional(),
  cooldownSeconds: cooldownSecondsSchema,
}).passthrough()

export const cameraMotionConfigSchema = z.object({
  deviceId: cameraIdSchema,
  edge: z.enum(CAMERA_MOTION_EDGES.map((edge) => edge.value) as [CameraMotionEdge, ...CameraMotionEdge[]]).optional(),
  cooldownSeconds: cooldownSecondsSchema,
}).passthrough()
