import React from 'react'
import { Alert, AlertTitle, Typography, Link } from '@mui/material'

interface CancellationChainViewProps {
  supersededByExecutionId?: string | null
  workflowId?: string

  onNavigateToExecution?: (executionId: string) => void
}

export const CancellationChainView: React.FC<CancellationChainViewProps> = ({
  supersededByExecutionId,
  onNavigateToExecution,
}) => {
  if (!supersededByExecutionId) return null

  return (
    <Alert severity="warning" sx={{ mb: 1 }}>
      <AlertTitle>Run superseded</AlertTitle>
      <Typography variant="body2">
        This run was cancelled because a newer execution started (restart-mode concurrency policy).
        {onNavigateToExecution ? (
          <>
            {' '}
            <Link
              component="button"
              variant="body2"
              onClick={() => onNavigateToExecution(supersededByExecutionId)}
            >
              View superseding run {supersededByExecutionId.slice(0, 8)}
            </Link>
          </>
        ) : (
          <> Superseding run: {supersededByExecutionId.slice(0, 8)}</>
        )}
      </Typography>
    </Alert>
  )
}
