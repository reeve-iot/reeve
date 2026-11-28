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
import { PageHeader } from '../../../../components/PageHeader'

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
  const isTerminal =
    execution.status === 'Completed' ||
    execution.status === 'Failed' ||
    execution.status === 'Cancelled'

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
              color={
                execution.status === 'Running'
                  ? 'primary'
                  : execution.status === 'Sleeping'
                  ? 'info'
                  : execution.status === 'Waiting'
                  ? 'warning'
                  : execution.status === 'Completed'
                  ? 'success'
                  : execution.status === 'Failed'
                  ? 'error'
                  : 'default'
              }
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
              <Typography variant="body2">{execution.workflowVersion}</Typography>
            </Box>
            {execution.triggerSource && (
              <Box>
                <Typography variant="caption" color="textSecondary">
                  Trigger
                </Typography>
                <Typography variant="body2">{execution.triggerSource}</Typography>
              </Box>
            )}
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
            {execution.currentBlockPath ? (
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
                Current block: {execution.currentBlockPath}
              </Box>
            ) : (
              <Typography variant="body2" color="textSecondary">
                No block path recorded (execution has not advanced to a block, or has completed).
              </Typography>
            )}
          </Box>
        </Collapse>
      </Paper>

      {!isTerminal && canCancel && (
        <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
          <Typography variant="subtitle2" gutterBottom>
            Actions
          </Typography>
          {cancelError && (
            <Alert severity="error" sx={{ mb: 1, ml: -2 }} onClose={() => setCancelError(null)}>
              {cancelError}
            </Alert>
          )}
          <Button
            variant="outlined"
            color="error"
            startIcon={<CancelOutlinedIcon />}
            onClick={() => cancelMutation.mutate()}
            disabled={cancelMutation.isPending}
            size="small"
          >
            {cancelMutation.isPending ? 'Cancelling…' : 'Cancel execution'}
          </Button>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
            This will attempt a CAS transition to Cancelled. The request will be rejected (409) if the
            execution is already in a terminal state or has been claimed by another replica.
          </Typography>
        </Paper>
      )}

      {isTerminal && (
        <Alert severity="info" variant="outlined">
          This execution is in a terminal state ({execution.status}) and cannot be modified.
        </Alert>
      )}
    </Box>
  )
}
