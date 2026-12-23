import { useState } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import CancelOutlinedIcon from '@mui/icons-material/CancelOutlined'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'

import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { usePermissions } from '../../../auth/authStore'
import { StateTimeline } from './StateTimeline'
import { versionText } from './pluginRuns'
import { PageHeader } from '../../../../components/PageHeader'
import type { WorkflowExecutionSummaryResponse } from '../../../../contracts/automationContracts'

type ExecutionStatus = WorkflowExecutionSummaryResponse['status']

function executionStatusColor(status: ExecutionStatus): 'primary' | 'info' | 'warning' | 'success' | 'error' | 'default' {
  switch (status) {
    case 'Running': return 'primary'
    case 'Sleeping': return 'info'
    case 'Waiting': return 'warning'
    case 'Completed': return 'success'
    case 'Failed': return 'error'
    default: return 'default'
  }
}

function isTerminalStatus(status: ExecutionStatus): boolean {
  return status === 'Completed' || status === 'Failed' || status === 'Cancelled'
}

function renderCurrentBlock(currentBlockPath: string | null | undefined) {
  if (!currentBlockPath) {
    return (
            <Typography variant="body2" color="textSecondary">
              No block path recorded (execution has not advanced to a block, or has completed).
            </Typography>
    )
  }
  return (
          <Box
            component="pre"
            sx={{
              fontFamily: 'monospace',
              fontSize: '0.75rem',
              background: (theme) => theme.vars.palette.action.hover,
              p: 1.5,
              borderRadius: 1,
              overflow: 'auto',
              maxHeight: 400,
              whiteSpace: 'pre-wrap',
              wordBreak: 'break-all',
              m: 0,
            }}
          >
            Current block: {currentBlockPath}
          </Box>
  )
}

function renderTrigger(triggerSource: string | null | undefined) {
  if (!triggerSource) return null
  return (
    <Box>
      <Typography variant="caption" color="textSecondary">
        Trigger
      </Typography>
      <Typography variant="body2">{triggerSource}</Typography>
    </Box>
  )
}

function renderCancelPanel({ cancelError, pending, onDismissError, onCancel }: {
  cancelError: string | null
  pending: boolean
  onDismissError: () => void
  onCancel: () => void
}) {
  return (
    <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
      <Typography variant="subtitle2" gutterBottom>
        Actions
      </Typography>
      {cancelError && (
        <Alert severity="error" sx={{ mb: 1, ml: -2 }} onClose={onDismissError}>
          {cancelError}
        </Alert>
      )}
      <Button
        variant="outlined"
        color="error"
        startIcon={<CancelOutlinedIcon />}
        onClick={onCancel}
        disabled={pending}
        size="small"
      >
        {pending ? 'Cancelling…' : 'Cancel execution'}
      </Button>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
        The run is cancelled and a block that is running is stopped. A run that has already ended
        cannot be cancelled: the request is refused.
      </Typography>
    </Paper>
  )
}

export function ExecutionDetailPage() {
  const { executionId } = useParams<{ executionId: string }>()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const canManage = permissions.includes('audit.view')
  const canCancel = permissions.includes('home.manage')

  const [variablesOpen, setVariablesOpen] = useState(false)
  const [cancelError, setCancelError] = useState<string | null>(null)

  const executionQuery = useQuery({
    queryKey: queryKeys.workflowExecutionState(executionId ?? ''),
    queryFn: ({ signal }) => apiClient.workflowExecutions.get(executionId ?? '', signal),
    enabled: canManage && !!executionId,
  })

  const cancelMutation = useMutation({
    mutationFn: () => apiClient.workflowExecutions.cancel(executionId ?? ''),
    onSuccess: () => {
      setCancelError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflowExecutionState(executionId ?? '') })
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflowExecutionStates() })
    },
    onError: (err: unknown) => {
      const message =
        err instanceof Error ? err.message : 'Failed to cancel execution. It may already be in a terminal state.'
      setCancelError(message)
    },
  })

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography color="errorText">You do not have permission to view workflow executions.</Typography>
      </Box>
    )
  }

  if (executionQuery.isLoading) {
    return (
      <Box sx={{ p: 3, display: 'flex', justifyContent: 'center' }}>
        <CircularProgress />
      </Box>
    )
  }

  if (executionQuery.isError || !executionQuery.data) {
    return (
      <Box sx={{ p: 3 }}>
        <Button
          startIcon={<ArrowBackIcon />}
          onClick={() => navigate('/app/admin/workflows/executions')}
          size="small"
          sx={{ mb: 2 }}
        >
          Back to list
        </Button>
        <Typography color="errorText">Failed to load execution. It may not exist or you may lack permissions.</Typography>
      </Box>
    )
  }

  const execution = executionQuery.data
  const isTerminal = isTerminalStatus(execution.status)

  return (
    <Box sx={{ p: 3 }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        onClick={() => navigate('/app/admin/workflows/executions')}
        aria-label="Back to executions list"
        sx={{ mb: 1, ml: -2 }}
      >
        Executions
      </Button>
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Execution detail"
          subtitle="Run history for this workflow. This is live operational state, not a backup."
        />
      </Box>

      <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
        <Stack spacing={1}>
          <Stack direction="row" spacing={2} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
            <Typography variant="subtitle2">Status</Typography>
            <Chip
              label={execution.status}
              size="small"
              color={executionStatusColor(execution.status)}
            />
            {execution.ownedByReplicaId && (
              <Typography variant="caption" color="textSecondary">
                Replica: <code>{execution.ownedByReplicaId}</code>
              </Typography>
            )}
            <Typography variant="caption" color="textSecondary">
              Row version: {execution.version}
            </Typography>
          </Stack>

          <Divider />

          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ flexWrap: 'wrap' }}>
            <Box>
              <Typography variant="caption" color="textSecondary">
                Execution ID
              </Typography>
              <Typography variant="body2" sx={{ fontFamily: 'monospace', fontSize: '0.8rem' }}>
                {execution.executionId}
              </Typography>
            </Box>
            <Box>
              <Typography variant="caption" color="textSecondary">
                Workflow ID
              </Typography>
              <Typography variant="body2" sx={{ fontFamily: 'monospace', fontSize: '0.8rem' }}>
                {execution.workflowId}
              </Typography>
            </Box>
            <Box>
              <Typography variant="caption" color="textSecondary">
                Version
              </Typography>
              <Typography variant="body2">{versionText(execution.workflowVersion)}</Typography>
            </Box>
            {renderTrigger(execution.triggerSource)}
          </Stack>
        </Stack>
      </Paper>

      <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
        <StateTimeline execution={execution} />
      </Paper>

      <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
        <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
          <Typography variant="subtitle2">Execution variables</Typography>
          <IconButton
            size="small"
            onClick={() => setVariablesOpen((v) => !v)}
            aria-label={variablesOpen ? 'Collapse variables' : 'Expand variables'}
          >
            {variablesOpen ? <ExpandLessIcon fontSize="small" /> : <ExpandMoreIcon fontSize="small" />}
          </IconButton>
        </Stack>
        <Collapse in={variablesOpen} unmountOnExit>
          <Box sx={{ mt: 1 }}>
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
              Current variable snapshot for this execution. Serialised as canonical JSON (sorted keys, ISO-8601 UTC).
              Variables are NOT logged and are NOT exported via configuration backup.
            </Typography>
            {renderCurrentBlock(execution.currentBlockPath)}
          </Box>
        </Collapse>
      </Paper>

      {!isTerminal && canCancel && renderCancelPanel({
        cancelError,
        pending: cancelMutation.isPending,
        onDismissError: () => setCancelError(null),
        onCancel: () => cancelMutation.mutate(),
      })}

      {isTerminal && (
        <Alert severity="info" variant="outlined">
          This execution is in a terminal state ({execution.status}) and cannot be modified.
        </Alert>
      )}
    </Box>
  )
}
