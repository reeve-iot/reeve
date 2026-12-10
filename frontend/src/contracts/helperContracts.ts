import { z } from 'zod'
import {
  createHelperRequestSchema as createHelperRequestWireSchema,
  helperSchema as helperWireSchema,
  type HelperType,
  updateHelperRequestSchema as updateHelperRequestWireSchema,
} from './generated/automations'
import { formatTimestamp } from '../lib/formatDate'

export const supportedHelperTypes = ['Boolean', 'Number', 'Counter', 'DateTime', 'ExpressionDerived'] as const
export type SupportedHelperType = (typeof supportedHelperTypes)[number]

export const helperEvaluationStatusSchema = z.enum([
  'Unknown',
  'Ok',
  'Null',
  'UnresolvedReference',
  'SyntaxError',
  'EvaluationError',
])
export type HelperEvaluationStatus = z.infer<typeof helperEvaluationStatusSchema>

export type BooleanHelperConfig = Record<string, never>

export interface NumberHelperConfig {
  min?: number | null
  max?: number | null
  step?: number | null
  unit?: string | null
}

export interface CounterHelperConfig {
  min?: number | null
  max?: number | null
  wrapAround?: boolean | null
  defaultIncrement?: number | null
}

export interface DateTimeHelperConfig {
  precision?: 'date' | 'minute' | 'second' | null
}

export type HelperConfig =
  | BooleanHelperConfig
  | NumberHelperConfig
  | CounterHelperConfig
  | DateTimeHelperConfig

export const helperSchema = helperWireSchema.extend({
  lastEvaluationStatus: helperEvaluationStatusSchema.optional(),
})
export type Helper = z.infer<typeof helperSchema>

export function isHelperEvaluationBroken(helper: Helper): boolean {
  const status = helper.lastEvaluationStatus
  return status !== undefined && status !== 'Unknown' && status !== 'Ok' && status !== 'Null'
}

export function describeHelperEvaluationStatus(helper: Helper): string | null {
  switch (helper.lastEvaluationStatus) {
    case 'UnresolvedReference':
      return 'A reference in this expression no longer resolves, so the value below is the last one that worked.'
    case 'SyntaxError':
      return 'The stored expression no longer parses, so it is not being evaluated.'
    case 'EvaluationError':
      return 'The expression failed while evaluating, so the value below is the last one that worked.'
    default:
      return null
  }
}

export const HELPER_RESULT_SCALARS = ['Boolean', 'Int', 'Number', 'String', 'DateTime'] as const
export const HELPER_RESULT_TYPES: readonly string[] = HELPER_RESULT_SCALARS.flatMap((scalar) => [
  scalar,
  `${scalar}?`,
  `Collection<${scalar}>`,
  `Collection<${scalar}>?`,
])

export const EXPRESSION_MAX_LENGTH = 4096

export const DEBOUNCE_MAX_MS = 600_000

export const createHelperRequestSchema = createHelperRequestWireSchema.extend({
  name: createHelperRequestWireSchema.shape.name.min(1).max(64),
  displayName: createHelperRequestWireSchema.shape.displayName.min(1),
})
export type CreateHelperRequest = z.infer<typeof createHelperRequestSchema>

export const updateHelperRequestSchema = updateHelperRequestWireSchema.extend({
  displayName: updateHelperRequestWireSchema.shape.displayName.min(1),
})
export type UpdateHelperRequest = z.infer<typeof updateHelperRequestSchema>

export const HELPER_NAME_REGEX = /^[a-z0-9_]{1,64}$/

export function parseHelperConfig(configJson: string | null | undefined): HelperConfig {
  if (!configJson) return {}
  try {
    return JSON.parse(configJson) as HelperConfig
  } catch {
    return {}
  }
}

export function parseHelperValue(type: HelperType, valueJson: string | null | undefined): boolean | number | string | null {
  if (!valueJson) return null
  const raw = valueJson.trim()
  if (type === 'Boolean') {
    return raw === 'true'
  }
  if (type === 'Number' || type === 'Counter') {
    const n = Number(raw)
    return Number.isFinite(n) ? n : null
  }
  return raw
}

export function epochSecondsToLocalInputValue(
  valueJson: string | null | undefined,
  precision: DateTimeHelperConfig['precision'] = 'minute',
): string {
  const text = (valueJson ?? '').trim()
  const seconds = Number(text)
  if (text === '' || !Number.isFinite(seconds)) return ''
  const date = new Date(seconds * 1000)
  if (Number.isNaN(date.getTime())) return ''
  const pad = (n: number) => String(n).padStart(2, '0')
  const ymd = `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`
  if (precision === 'date') return ymd
  const hm = `${pad(date.getHours())}:${pad(date.getMinutes())}`
  return precision === 'second' ? `${ymd}T${hm}:${pad(date.getSeconds())}` : `${ymd}T${hm}`
}

export function localInputValueToEpochSeconds(inputValue: string): number | null {
  if (!inputValue.trim()) return null
  const parsed = new Date(inputValue)
  const ms = parsed.getTime()
  if (Number.isNaN(ms)) return null
  return Math.floor(ms / 1000)
}

export function formatInstantForDisplay(
  valueJson: string | null | undefined,
  precision: DateTimeHelperConfig['precision'] = 'minute',
): string {
  const text = (valueJson ?? '').trim()
  const seconds = Number(text)
  if (text === '' || !Number.isFinite(seconds)) return formatHelperValueForDisplay(valueJson)
  const date = new Date(seconds * 1000)
  if (Number.isNaN(date.getTime())) return formatHelperValueForDisplay(valueJson)
  return formatTimestamp(date, { variant: precision === 'date' ? 'date' : precision === 'second' ? 'precise' : 'absolute' })
}

export function formatHelperValueForDisplay(valueJson: string | null | undefined): string {
  if (valueJson == null) return ''
  const raw = valueJson.trim()
  if (raw === '') return ''
  let parsed: unknown
  try {
    parsed = JSON.parse(raw)
  } catch {
    return raw
  }
  const value =
    parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed) && 'value' in parsed
      ? (parsed as { value: unknown }).value
      : parsed
  if (value === null) return 'null'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value as string | number | boolean | bigint | null | undefined)
}
