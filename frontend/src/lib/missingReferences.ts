import type { MissingReferenceResponse } from '../contracts/generated/automations'
import { ApiError } from './apiErrors'
import { pluralize } from './plural'

type RemovedTargetRef = Pick<MissingReferenceResponse, 'kind' | 'targetId'>

const TARGET_KINDS = ['device', 'helper', 'scene', 'workflow', 'geofence'] as const

type TargetKind = (typeof TARGET_KINDS)[number]

export function targetKind(kind: string): TargetKind {
  return TARGET_KINDS.find((known) => known === kind) ?? 'device'
}

export function describeRemovedTargets(references: readonly RemovedTargetRef[]): string {
  const parts = TARGET_KINDS
    .map((kind) => [kind, new Set(references.filter((reference) => targetKind(reference.kind) === kind).map((reference) => reference.targetId)).size] as const)
    .filter(([, count]) => count > 0)
    .map(([kind, count]) => pluralize(count, `removed ${kind}`))
  return parts.length < 2 ? parts.join('') : `${parts.slice(0, -1).join(', ')} and ${parts[parts.length - 1]}`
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
