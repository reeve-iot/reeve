import React from 'react'
import { IconButton, Tooltip, CircularProgress } from '@mui/material'
import BugReportIcon from '@mui/icons-material/BugReport'
import StopIcon from '@mui/icons-material/Stop'

interface DebugToolbarButtonProps {
  isActive: boolean
  isLoading: boolean
  onStart: () => void
  onStop: () => void
  disabled?: boolean
}

export const DebugToolbarButton: React.FC<DebugToolbarButtonProps> = ({
  isActive,
  isLoading,
  onStart,
  onStop,
  disabled,
}) => {
  if (isLoading) {
    return (
      <Tooltip title="Starting debug session...">
        <span>
          <IconButton disabled aria-label="Debug session loading">
            <CircularProgress size={20} />
          </IconButton>
        </span>
      </Tooltip>
    )
  }

  if (isActive) {
    return (
      <Tooltip title="Stop debug session">
        <IconButton
          color="error"
          onClick={onStop}
          aria-label="Stop debug session"
          data-testid="workflow-debug-stop-button"
        >
          <StopIcon />
        </IconButton>
      </Tooltip>
    )
  }

  return (
    <Tooltip title="Start debug session">
      <span>
        <IconButton
          color="default"
          onClick={onStart}
          disabled={disabled}
          aria-label="Start debug session"
          data-testid="workflow-debug-start-button"
        >
          <BugReportIcon />
        </IconButton>
      </span>
    </Tooltip>
  )
}
