import React from 'react'
import {
  DndContext,
  PointerSensor,
  useSensor,
  useSensors,
  closestCenter,
  type DragEndEvent
} from '@dnd-kit/core'
import { Box } from '@mui/material'
import type { DashboardDefinition, Widget, Container } from '../types'
import { ContainerNode } from './ContainerNode'
import { useDashboardStore } from '../store/dashboardStore'
import type { RemovedTargetsByWidget } from '../removedTargets'

interface DashboardCanvasProps {
  definition: DashboardDefinition
  isEditMode: boolean
  readOnly?: boolean
  onAddWidget?: (containerId: string) => void
  onConfigureWidget?: (containerId: string, widget: Widget) => void
  removedTargets?: RemovedTargetsByWidget
}

export const DashboardCanvas: React.FC<DashboardCanvasProps> = ({
  definition,
  isEditMode,
  readOnly = false,
  onAddWidget,
  onConfigureWidget,
  removedTargets,
}) => {
  const moveWidget = useDashboardStore((s) => s.moveWidget)

  const sensors = useSensors(
    useSensor(PointerSensor, {
      activationConstraint: {
        distance: 8,
      },
    })
  )

  const handleDragEnd = (event: DragEndEvent) => {
    const { active, over } = event
    if (!over || active.id === over.id) return

    const activeData = active.data.current
    const overData = over.data.current

    if (activeData?.type === 'widget') {
      const srcContainerId = activeData.containerId
      const widgetId = activeData.widgetId

      let dstContainerId = srcContainerId
      let toIndex = -1

      if (overData?.type === 'widget') {
        dstContainerId = overData.containerId
        const dstContainer = findContainer(definition.rootContainer, dstContainerId)
        if (dstContainer) {
          toIndex = dstContainer.widgets.findIndex(w => w.id === over.id)
        }
      } else if (overData?.type === 'container') {
        dstContainerId = overData.containerId
        const dstContainer = findContainer(definition.rootContainer, dstContainerId)
        toIndex = dstContainer?.widgets.length ?? 0
      }

      if (dstContainerId && toIndex !== -1) {
        moveWidget(srcContainerId, dstContainerId, widgetId, toIndex)
      }
    }
  }

  function findContainer(container: Container, id: string): Container | null {
    if (container.id === id) return container
    for (const child of container.children) {
      const found = findContainer(child, id)
      if (found) return found
    }
    return null
  }

  return (
    <Box sx={{ width: '100%', height: '100%', minHeight: '400px', backgroundColor: 'background.default', position: 'relative' }}>
      <DndContext
        sensors={sensors}
        collisionDetection={closestCenter}
        onDragEnd={handleDragEnd}
      >
        <ContainerNode
          container={definition.rootContainer}
          isEditMode={isEditMode}
          readOnly={readOnly}
          onAddWidget={onAddWidget}
          onConfigureWidget={onConfigureWidget}
          removedTargets={removedTargets}
        />
      </DndContext>
    </Box>
  )
}
