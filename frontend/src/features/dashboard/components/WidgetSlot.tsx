import React, { useCallback, useMemo, useState } from 'react'
import { useSortable } from '@dnd-kit/sortable'
import { CSS } from '@dnd-kit/utilities'
import { Alert, Box } from '@mui/material'
import { ErrorBoundary } from '../../../components/ErrorBoundary'
import { usePermissions } from '../../auth/authStore'
import { WidgetWrapper } from '../widgets/WidgetWrapper'
import { definitionOf } from '../definitions/widgetDefinitions'
import type { RemovedTarget } from '../removedTargets'
import { RemovedTargetReportContext } from '../../widget-sdk/react/removedTargetReport'
import type { Widget } from '../types'

interface WidgetSlotProps {
  widget: Widget
  containerId: string
  isEditMode: boolean
  readOnly?: boolean
  onConfigure: () => void
  onDelete: () => void
  removedTargets?: readonly RemovedTarget[]
}

const NO_TARGETS: readonly RemovedTarget[] = []

function WidgetFailed() {
  return (
    <Alert severity="error" variant="outlined" data-testid="widget-failed">
      This widget could not be shown.
    </Alert>
  )
}

export const WidgetSlot: React.FC<WidgetSlotProps> = ({
  widget,
  containerId,
  isEditMode,
  readOnly = false,
  onConfigure,
  onDelete,
  removedTargets = NO_TARGETS,
}) => {
  const {
    attributes,
    listeners,
    setNodeRef,
    transform,
    transition,
    isDragging
  } = useSortable({
    id: widget.id,
    data: {
      type: 'widget',
      widgetId: widget.id,
      containerId
    },
    disabled: !isEditMode || readOnly
  })

  const style = {
    transform: CSS.Transform.toString(transform),
    transition,
    opacity: isDragging ? 0.4 : 1,
    height: '100%',
    display: 'flex',
    flexDirection: 'column' as const
  }
  const [reported, setReported] = useState<readonly RemovedTarget[]>(NO_TARGETS)
  const report = useCallback((target: RemovedTarget) => {
    setReported((previous) => [...previous, target])
    return () => setReported((previous) => previous.filter((entry) => entry !== target))
  }, [])
  const definition = definitionOf(widget)
  const removedNotice = useMemo(() => {
    const saved = removedTargets.filter((target) => definition.names(widget, target))
    const fresh = reported.filter((target) => !saved.some((entry) => entry.kind === target.kind && entry.targetId === target.targetId))
    const targets = [...saved, ...fresh]
    return targets.length === 0 ? null : definition.describeRemoved(widget, targets)
  }, [definition, widget, removedTargets, reported])

  const permissions = usePermissions()
  const hidden = definition.visibleTo && !definition.visibleTo((...codes) => codes.some((code) => permissions.includes(code)))
  if (hidden && !isEditMode) return null
  const canEdit = isEditMode && !readOnly
  const sortableAttributes = canEdit ? attributes : undefined

  return (
    <Box ref={setNodeRef} style={style} {...sortableAttributes}>
      <WidgetWrapper
        widget={widget}
        isEditMode={isEditMode}
        readOnly={readOnly}
        onConfigure={onConfigure}
        onDelete={onDelete}
        dragHandleProps={canEdit ? listeners : undefined}
        removedNotice={removedNotice}
        onRemoveWidget={canEdit ? onDelete : undefined}
      >
        <RemovedTargetReportContext.Provider value={report}>
          <ErrorBoundary key={JSON.stringify(widget)} fallback={<WidgetFailed />}>
            <definition.Component widget={widget} isEditMode={isEditMode} readOnly={readOnly} />
          </ErrorBoundary>
        </RemovedTargetReportContext.Provider>
      </WidgetWrapper>
    </Box>
  )
}
