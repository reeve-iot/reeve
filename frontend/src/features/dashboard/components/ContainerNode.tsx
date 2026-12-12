import React from 'react'
import { Box, Paper, IconButton, Typography, Button, Tooltip, Stack, useMediaQuery, useTheme } from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import VerticalSplitIcon from '@mui/icons-material/VerticalSplit'
import HorizontalSplitIcon from '@mui/icons-material/HorizontalSplit'
import DeleteIcon from '@mui/icons-material/Delete'
import { SortableContext, verticalListSortingStrategy } from '@dnd-kit/sortable'
import { useDroppable } from '@dnd-kit/core'
import type { Container, Widget } from '../types'
import { WidgetSlot } from './WidgetSlot'
import { ResizeHandle } from './ResizeHandle'
import { useDashboardStore } from '../store/dashboardStore'
import type { RemovedTargetsByWidget } from '../removedTargets'

export const CONTAINER_TOOLBAR_INSET_PX = 38

export const GRID_FLOW_COLUMN_PX = 460

interface ContainerNodeProps {
  container: Container
  isEditMode: boolean
  readOnly?: boolean
  onAddWidget?: (containerId: string) => void
  onConfigureWidget?: (containerId: string, widget: Widget) => void
  removedTargets?: RemovedTargetsByWidget
}

function leafPaperSx(isMobile: boolean, isEditMode: boolean) {
  return {
    height: isMobile ? 'auto' : '100%',
    minHeight: isMobile ? 180 : undefined,
    display: 'flex',
    flexDirection: 'column',
    position: 'relative',
    overflow: 'hidden',
    backgroundColor: isEditMode ? 'action.hover' : 'background.paper',
    border: isEditMode ? '1px dashed' : 'none',
    borderColor: 'divider',
    transition: 'background-color 0.2s'
  } as const
}

function leafContentSx(isMobile: boolean, isEditMode: boolean) {
  return {
    flex: 1,
    overflowY: isMobile ? 'visible' : 'auto',
    p: 1,
    pt: isEditMode ? `${CONTAINER_TOOLBAR_INSET_PX}px` : 1,
  } as const
}

function gridFlowStackProps(flowsAsGrid: boolean) {
  return {
    spacing: flowsAsGrid ? 0 : 1,
    'data-testid': flowsAsGrid ? 'container-grid-flow' : undefined,
    sx: flowsAsGrid ? { display: 'block', columnWidth: `${GRID_FLOW_COLUMN_PX}px`, columnGap: 2 } : undefined,
  }
}

function splitContainerSx(isMobile: boolean, isColumns: boolean) {
  return {
    display: 'flex',
    flexDirection: isMobile ? 'column' : isColumns ? 'row' : 'column',
    width: '100%',
    height: isMobile ? 'auto' : '100%',
    overflow: 'hidden'
  } as const
}

function childSlotSx(isMobile: boolean, isColumns: boolean, size: number) {
  return {
    flex: isMobile ? '0 0 auto' : `0 0 ${size}%`,
    width: isMobile ? '100%' : isColumns ? `${size}%` : '100%',
    height: isMobile ? 'auto' : isColumns ? '100%' : `${size}%`,
    overflow: 'hidden'
  } as const
}

export const ContainerNode: React.FC<ContainerNodeProps> = ({
  container,
  isEditMode,
  readOnly = false,
  onAddWidget,
  onConfigureWidget,
  removedTargets,
}) => {
  const splitContainer = useDashboardStore((s) => s.splitContainer)
  const removeContainer = useDashboardStore((s) => s.removeContainer)
  const removeWidget = useDashboardStore((s) => s.removeWidget)

  const theme = useTheme()
  const isMobile = useMediaQuery(theme.breakpoints.down('sm'))

  const { setNodeRef } = useDroppable({
    id: container.id,
    data: {
      type: 'container',
      containerId: container.id
    }
  })

  if (container.layout === 'leaf') {
    const flowsAsGrid = container.flow === 'grid' && !isEditMode
    return (
      <Paper
        ref={setNodeRef}
        elevation={0}
        sx={leafPaperSx(isMobile, isEditMode)}
      >
        {isEditMode && (
          <Box
            sx={{
              position: 'absolute',
              top: 4,
              right: 4,
              display: 'flex',
              gap: 0.5,
              zIndex: 2,
              opacity: 0,
              '.MuiPaper-root:hover &': { opacity: 1 },
              transition: 'opacity 0.2s'
            }}
          >
            <Tooltip title="Split vertically">
              <IconButton
                size="small"
                onClick={() => splitContainer(container.id, 'columns')}
                aria-label="Split vertically"
                data-testid="container-split-vertical"
              >
                <VerticalSplitIcon fontSize="small" />
              </IconButton>
            </Tooltip>
            <Tooltip title="Split horizontally">
              <IconButton
                size="small"
                onClick={() => splitContainer(container.id, 'rows')}
                aria-label="Split horizontally"
                data-testid="container-split-horizontal"
              >
                <HorizontalSplitIcon fontSize="small" />
              </IconButton>
            </Tooltip>
            <Tooltip title="Remove container">
              <IconButton
                size="small"
                color="error"
                onClick={() => removeContainer(container.id)}
                aria-label="Remove container"
                data-testid="container-remove"
              >
                <DeleteIcon fontSize="small" />
              </IconButton>
            </Tooltip>
          </Box>
        )}

        <Box
          data-testid="container-content"
          sx={leafContentSx(isMobile, isEditMode)}
        >
          <SortableContext
            items={container.widgets.map(w => w.id)}
            strategy={verticalListSortingStrategy}
          >
            <Stack
              {...gridFlowStackProps(flowsAsGrid)}
            >
              {container.widgets.map((widget) => {
                const slot = (
                  <WidgetSlot
                    key={widget.id}
                    widget={widget}
                    containerId={container.id}
                    isEditMode={isEditMode}
                    readOnly={readOnly}
                    onConfigure={() => onConfigureWidget?.(container.id, widget)}
                    onDelete={() => removeWidget(container.id, widget.id)}
                    removedTargets={removedTargets?.get(widget.id)}
                  />
                )
                return flowsAsGrid ? (
                  <Box key={widget.id} sx={{ breakInside: 'avoid', mb: 1.5 }}>
                    {slot}
                  </Box>
                ) : (
                  slot
                )
              })}
            </Stack>
          </SortableContext>

          {isEditMode && (
            <Box sx={{ mt: 1, display: 'flex', justifyContent: 'center' }}>
              <Button
                variant="outlined"
                size="small"
                startIcon={<AddIcon />}
                onClick={() => onAddWidget?.(container.id)}
              >
                Add widget
              </Button>
            </Box>
          )}

          {!isEditMode && !readOnly && container.widgets.length === 0 && (
            <Box sx={{
              height: '100%',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'center',
              color: 'text.disabled'
            }}>
              <Typography variant="body2">No widgets yet.</Typography>
            </Box>
          )}
        </Box>
      </Paper>
    )
  }

  const isColumns = container.layout === 'columns'

  return (
    <Box
      sx={splitContainerSx(isMobile, isColumns)}
    >
      {container.children.map((child, index) => (
        <React.Fragment key={child.id}>
          <Box
            sx={childSlotSx(isMobile, isColumns, container.sizes[index])}
          >
            <ContainerNode
              container={child}
              isEditMode={isEditMode}
              readOnly={readOnly}
              onAddWidget={onAddWidget}
              onConfigureWidget={onConfigureWidget}
              removedTargets={removedTargets}
            />
          </Box>
          {!isMobile && !readOnly && index < container.children.length - 1 && (
            <ResizeHandle
              direction={container.layout as 'rows' | 'columns'}
              parentId={container.id}
              index={index}
              sizes={container.sizes}
            />
          )}
        </React.Fragment>
      ))}
    </Box>
  )
}
