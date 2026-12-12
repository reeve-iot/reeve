import { parseQuantity } from '../workloads/deployment/parseQuantity'
import type { WorkloadUpdateWorkloadDiff } from '../../contracts/generated/workloads'

export const RESOURCE_AXES = ['requestsCpu', 'requestsMemory', 'limitsCpu', 'limitsMemory'] as const
export type ResourceAxis = (typeof RESOURCE_AXES)[number]

export const RESOURCE_AXIS_LABELS: Record<ResourceAxis, string> = {
  requestsCpu: 'requests.cpu',
  requestsMemory: 'requests.memory',
  limitsCpu: 'limits.cpu',
  limitsMemory: 'limits.memory',
}

export interface AdoptableAxis {
  axis: ResourceAxis
  from: string | null
  to: string | null
  override: string | null
  overrideBelowNewDeclaration: boolean
}

export interface AdoptableWorkload {
  workloadId: string
  axes: AdoptableAxis[]
}

const CPU_AXES: ReadonlySet<string> = new Set(['requestsCpu', 'limitsCpu'])

function parseMillicores(value: string): number | null {
  const m = /^(\d+(?:\.\d+)?)(m)?$/.exec(value.trim())
  if (!m) return null
  const n = Number(m[1])
  if (!Number.isFinite(n)) return null
  return m[2] === 'm' ? n : n * 1000
}

function parseAxis(axis: ResourceAxis, value: string | null | undefined): number | null {
  if (value === null || value === undefined || value.trim() === '') return null
  return CPU_AXES.has(axis) ? parseMillicores(value) : parseQuantity(value)
}

function axisMoved(axis: ResourceAxis, from: string | null, to: string | null): boolean {
  const a = parseAxis(axis, from)
  const b = parseAxis(axis, to)
  if (a === null && b === null) return false
  if (a === null || b === null) return true
  return a !== b
}

function adoptableAxes(
  w: WorkloadUpdateWorkloadDiff,
  overrides: NonNullable<WorkloadUpdateWorkloadDiff['operatorResourceOverrides']>,
): AdoptableAxis[] {
  const axes: AdoptableAxis[] = []
  for (const axis of RESOURCE_AXES) {
    const override = overrides[axis] ?? null
    if (override === null) continue

    const from = w.fromResources?.[axis] ?? null
    const to = w.toResources?.[axis] ?? null
    if (!axisMoved(axis, from, to)) continue

    const overrideValue = parseAxis(axis, override)
    const toValue = parseAxis(axis, to)
    axes.push({
      axis,
      from,
      to,
      override,
      overrideBelowNewDeclaration:
        overrideValue !== null && toValue !== null && overrideValue < toValue,
    })
  }
  return axes
}

export function adoptableWorkloads(
  workloads: readonly WorkloadUpdateWorkloadDiff[],
): AdoptableWorkload[] {
  const result: AdoptableWorkload[] = []

  for (const w of workloads) {
    if (w.isAdded || !w.resourcesChanged) continue
    const overrides = w.operatorResourceOverrides
    if (!overrides) continue

    const axes = adoptableAxes(w, overrides)
    if (axes.length > 0) result.push({ workloadId: w.workloadId, axes })
  }

  return result
}
