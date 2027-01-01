import React, { useCallback, useMemo, useState } from 'react'
import { useSortable } from '@dnd-kit/sortable'
import { CSS } from '@dnd-kit/utilities'
import { Alert, Box } from '@mui/material'
import { ErrorBoundary } from '../../../components/ErrorBoundary'
import { useHasAnyPermission } from '../../auth/authStore'
import { WidgetWrapper } from '../widgets/WidgetWrapper'
import { DeviceWidget } from '../widgets/DeviceWidget'
import { TextWidget } from '../widgets/TextWidget'
import { ClockWidget } from '../widgets/ClockWidget'
import { StatCardWidget } from '../widgets/StatCardWidget'
import { ImageWidget } from '../widgets/ImageWidget'
import { LinkWidget } from '../widgets/LinkWidget'
import { HistoricalChartWidget } from '../widgets/HistoricalChartWidget'
import { StatisticsTableWidget } from '../widgets/StatisticsTableWidget'
import { MapWidget } from '../widgets/MapWidget'
import { CameraWidget } from '../widgets/CameraWidget'
import { UtilityWidget } from '../widgets/UtilityWidget'
import { SceneWidget } from '../widgets/SceneWidget'
import { WeatherWidget } from '../widgets/WeatherWidget'
import { RoomSummaryWidget } from '../widgets/RoomSummaryWidget'
import { HelperBooleanWidget } from '../widgets/HelperBooleanWidget'
import { HelperNumberWidget } from '../widgets/HelperNumberWidget'
import { HelperCounterWidget } from '../widgets/HelperCounterWidget'
import { CustomWidgetRunner } from '../widgets/custom/CustomWidgetRunner'
import { describeWidgetRemovedTargets, widgetStillNames, type RemovedTarget } from '../removedTargets'
import { RemovedTargetReportContext } from '../../widget-sdk/react/removedTargetReport'
import type { Widget, HistoricalChartWidget as HistoricalChartWidgetType, StatisticsTableWidget as StatisticsTableWidgetType, MapWidget as MapWidgetType, CameraWidget as CameraWidgetType, UtilityWidget as UtilityWidgetType, SceneWidget as SceneWidgetType, WeatherWidget as WeatherWidgetType, RoomSummaryWidget as RoomSummaryWidgetType, HelperBooleanWidget as HelperBooleanWidgetType, HelperNumberWidget as HelperNumberWidgetType, HelperCounterWidget as HelperCounterWidgetType, CustomWidget as CustomWidgetType } from '../types'

function assertEveryWidgetTypeHandled(widget: never): null {
  return widget
}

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
  const removedNotice = useMemo(() => {
    const saved = removedTargets.filter((target) => widgetStillNames(widget, target))
    const fresh = reported.filter((target) => !saved.some((entry) => entry.kind === target.kind && entry.targetId === target.targetId))
    return describeWidgetRemovedTargets(widget, [...saved, ...fresh])
  }, [widget, removedTargets, reported])

  const canUseScenes = useHasAnyPermission('scenes.control', 'scenes.manage')
  if (widget.type === 'scene' && !canUseScenes && !isEditMode) return null
  const canEdit = isEditMode && !readOnly
  const sortableAttributes = canEdit ? attributes : undefined

  const renderWidgetContent = () => {
    switch (widget.type) {
      case 'device':
        return <DeviceWidget widget={widget} />
      case 'text':
        return <TextWidget widget={widget} />
      case 'clock':
        return <ClockWidget widget={widget} />
      case 'statCard':
        return <StatCardWidget widget={widget} />
      case 'image':
        return <ImageWidget widget={widget} />
      case 'link':
        return <LinkWidget widget={widget} />
      case 'historicalChart':
        return <HistoricalChartWidget widget={widget as HistoricalChartWidgetType} />
      case 'statisticsTable':
        return <StatisticsTableWidget widget={widget as StatisticsTableWidgetType} />
      case 'map':
        return <MapWidget widget={widget as MapWidgetType} />
      case 'camera':
        return <CameraWidget widget={widget as CameraWidgetType} />
      case 'utility':
        return <UtilityWidget widget={widget as UtilityWidgetType} />
      case 'scene':
        return <SceneWidget widget={widget as SceneWidgetType} />
      case 'weather':
        return <WeatherWidget widget={widget as WeatherWidgetType} />
      case 'room':
        return <RoomSummaryWidget widget={widget as RoomSummaryWidgetType} />
      case 'helperBoolean':
        return <HelperBooleanWidget widget={widget as HelperBooleanWidgetType} />
      case 'helperNumber':
        return <HelperNumberWidget widget={widget as HelperNumberWidgetType} />
      case 'helperCounter':
        return <HelperCounterWidget widget={widget as HelperCounterWidgetType} />
      case 'custom':
        return <CustomWidgetRunner widget={widget as CustomWidgetType} readOnly={readOnly} />
      default:
        return assertEveryWidgetTypeHandled(widget)
    }
  }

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
            {renderWidgetContent()}
          </ErrorBoundary>
        </RemovedTargetReportContext.Provider>
      </WidgetWrapper>
    </Box>
  )
}
