import type { MissingReferenceResponse } from '../contracts/generated/automations'
import { ApiError } from './apiErrors'
import { pluralize } from './plural'

type RemovedTargetRef = Pick<MissingReferenceResponse, 'kind' | 'targetId'>

export function describeRemovedTargets(references: readonly RemovedTargetRef[]): string {
  const devices = new Set(references.filter((reference) => reference.kind !== 'helper').map((reference) => reference.targetId)).size
  const helpers = new Set(references.filter((reference) => reference.kind === 'helper').map((reference) => reference.targetId)).size
  const parts: string[] = []
  if (devices > 0) parts.push(pluralize(devices, 'removed device'))
  if (helpers > 0) parts.push(pluralize(helpers, 'removed helper'))
  return parts.join(' and ')
}

export function describeRemovedDeviceActions(count: number): string {
  return count === 1 ? '1 action on a removed device' : `${pluralize(count, 'action')} on removed devices`
}

const REMOVED_TARGET_CODES: ReadonlySet<string> = new Set(['device.not-found', 'helper.not-found'])

export function isRemovedTarget(error: unknown): boolean {
  if (!(error instanceof ApiError) || error.status !== 404) return false
  if (error.errorCode !== undefined) return REMOVED_TARGET_CODES.has(error.errorCode)
  return isProblemDetailsNotFound(error.data)
}

function isProblemDetailsNotFound(body: unknown): boolean {
  return typeof body === 'object' && body !== null && (body as { status?: unknown }).status === 404
}
