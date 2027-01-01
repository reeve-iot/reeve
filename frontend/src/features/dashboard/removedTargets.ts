import type { MissingReferenceResponse } from '../../contracts/generated/automations'
import type { RemovedTarget } from '../widget-sdk/react/removedTargetReport'
import type { Container, DashboardDefinition } from './types'

export type { RemovedTarget }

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
