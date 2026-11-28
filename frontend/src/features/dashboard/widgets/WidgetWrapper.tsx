import React from 'react'
import Paper from '@mui/material/Paper'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import IconButton from '@mui/material/IconButton'
import SettingsIcon from '@mui/icons-material/Settings'
import DeleteIcon from '@mui/icons-material/Delete'
import DragIndicatorIcon from '@mui/icons-material/DragIndicator'
import type { Widget } from '../types'
import { RemovedTargetNotice } from './RemovedTargetNotice'

interface WidgetWrapperProps {
  widget: Widget
  isEditMode: boolean
  readOnly?: boolean
  onConfigure?: () => void
  onDelete?: () => void
  children: React.ReactNode
  dragHandleProps?: Record<string, unknown>
  removedNotice?: string | null
  onRemoveWidget?: () => void
}

export function WidgetWrapper({
  widget,
  isEditMode,
  readOnly = false,
  onConfigure,
  onDelete,
  children,
  dragHandleProps,
  removedNotice = null,
  onRemoveWidget,
}: WidgetWrapperProps) {
  const showEditAffordances = isEditMode && !readOnly
  return (
    <Paper
      elevation={2}
      data-testid={`dashboard-widget-${widget.type}`}
      sx={{
        height: '100%',
        display: 'flex',
        flexDirection: 'column',
        position: 'relative',
        overflow: 'hidden',
        '&:hover .widget-actions': {
          opacity: 1,
        },
      }}
    >
      <Box
        sx={{
          px: 2,
          py: 1,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          borderBottom: '1px solid',
          borderColor: 'divider',
          bgcolor: 'action.hover',
          minHeight: 40,
        }}
      >
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flex: 1, minWidth: 0 }}>
          {showEditAffordances && (
            <DragIndicatorIcon
              className="drag-handle"
              sx={{ cursor: 'grab', color: 'text.secondary', flexShrink: 0 }}
              {...dragHandleProps}
            />
          )}
          <Typography
            variant="subtitle2"
            data-testid="widget-header-title"
            sx={{
              fontWeight: 'bold',
              overflow: 'hidden',
              textOverflow: 'ellipsis',
              whiteSpace: 'nowrap',
            }}
          >
            {widget.label || (widget.type.charAt(0).toUpperCase() + widget.type.slice(1))}
          </Typography>
        </Box>

        {showEditAffordances && (
          <Box
            className="widget-actions"
            sx={{
              display: 'flex',
              gap: 0.5,
              opacity: 0,
              transition: 'opacity 0.2s',
            }}
          >
            <IconButton size="small" onClick={onConfigure} title="Configure" aria-label={`Configure ${widget.label || widget.type}`} data-testid="widget-configure-button">
              <SettingsIcon fontSize="small" />
            </IconButton>
            <IconButton size="small" onClick={onDelete} title="Delete" color="error" aria-label={`Delete ${widget.label || widget.type}`} data-testid="widget-delete-button">
              <DeleteIcon fontSize="small" />
            </IconButton>
          </Box>
        )}
      </Box>

      {removedNotice !== null && <RemovedTargetNotice message={removedNotice} onRemove={onRemoveWidget} />}

      <Box sx={{ flex: 1, overflow: 'auto', p: 1 }}>
        {children}
      </Box>
    </Paper>
  )
}
