import { createContext, useContext, useEffect } from 'react'
import type { MissingReferenceResponse } from '../../contracts/generated/automations'
import { describeRemovedTargets } from '../../lib/missingReferences'
import { pluralize } from '../../lib/plural'
import type { Container, DashboardDefinition, Widget } from './types'

export interface RemovedTarget {
  kind: 'device' | 'helper'
  targetId: string
  part?: string
}

export type RemovedTargetsByWidget = ReadonlyMap<string, readonly RemovedTarget[]>

function collectWidgetIds(container: Container, into: Set<string>): Set<string> {
  for (const widget of container.widgets) into.add(widget.id)
  for (const child of container.children) collectWidgetIds(child, into)
  return into
}

export function removedTargetsByWidget(
  definition: DashboardDefinition,
  references: readonly MissingReferenceResponse[],
): RemovedTargetsByWidget {
  const widgetIds = collectWidgetIds(definition.rootContainer, new Set())
  const byWidget = new Map<string, RemovedTarget[]>()
  for (const reference of references) {
    if (!reference.location.startsWith('widget:')) continue
    const segments = reference.location.slice('widget:'.length).split('/')
    const index = segments.findIndex((segment) => widgetIds.has(segment))
    if (index < 0) continue
    const target: RemovedTarget = {
      kind: reference.kind === 'helper' ? 'helper' : 'device',
      targetId: reference.targetId,
      part: segments[index + 1],
    }
    byWidget.set(segments[index], [...(byWidget.get(segments[index]) ?? []), target])
  }
  return byWidget
}

export function widgetStillNames(widget: Widget, target: RemovedTarget): boolean {
  const inPart = (entries: readonly { id: string; deviceId?: string }[]) =>
    entries.some((entry) => (target.part === undefined || entry.id === target.part) && entry.deviceId === target.targetId)
  switch (widget.type) {
    case 'device':
      return widget.deviceId === target.targetId
    case 'helperBoolean':
    case 'helperNumber':
    case 'helperCounter':
      return widget.helperId === target.targetId
    case 'historicalChart':
    case 'statisticsTable':
      return inPart(widget.series)
    case 'camera':
      return inPart(widget.cameras ?? [])
    default:
      return false
  }
}

function onRemovedDevices(count: number, singular: string, plural: string): string {
  return count === 1 ? `1 ${singular} on a removed device` : `${pluralize(count, singular, plural)} on removed devices`
}

export function describeWidgetRemovedTargets(widget: Widget, targets: readonly RemovedTarget[]): string | null {
  if (targets.length === 0) return null
  const parts = new Set(targets.map((target) => target.part ?? target.targetId)).size
  switch (widget.type) {
    case 'device':
      return 'Device removed'
    case 'helperBoolean':
    case 'helperNumber':
    case 'helperCounter':
      return 'Helper removed'
    case 'historicalChart':
    case 'statisticsTable':
      return onRemovedDevices(parts, 'series', 'series')
    case 'camera':
      return (widget.cameras?.length ?? 0) <= 1 ? 'Camera device removed' : onRemovedDevices(parts, 'camera', 'cameras')
    case 'custom':
      return parts === 1 ? 'Bound device removed' : `${pluralize(parts, 'bound device')} removed`
    default:
      return `Refers to ${describeRemovedTargets(targets)}`
  }
}

export const RemovedTargetReportContext = createContext<((target: RemovedTarget) => () => void) | null>(null)

export function useReportRemovedTargets(targets: readonly RemovedTarget[]): void {
  const report = useContext(RemovedTargetReportContext)
  const key = targets.map((target) => `${target.kind}|${target.targetId}`).sort().join(',')
  useEffect(() => {
    if (report === null || key === '') return
    const unregister = key.split(',').map((entry) => {
      const [kind, targetId] = entry.split('|')
      return report({ kind: kind === 'helper' ? 'helper' : 'device', targetId })
    })
    return () => unregister.forEach((release) => release())
  }, [report, key])
}
