import { useState, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Stack from '@mui/material/Stack'
import Divider from '@mui/material/Divider'
import ToggleButton from '@mui/material/ToggleButton'
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { StatusPill } from '../../ui/StatusPill'
import { formatWorkflowExecutionStatus, getWorkflowExecutionStatusTone } from '../../ui/statusTone'
import { ExecutionCanvasViewer } from './ExecutionCanvasViewer'
import type { WorkflowExecutionDetailResponse } from '../../../contracts/automationContracts'
import { describeExecutionError, describeExecutionFailureReason } from './executionFailureReason'
import { Timestamp } from '../../../lib/Timestamp'
import { ExecutionStepsView } from './ExecutionStepsView'
import { ExecutionLogsView } from './ExecutionLogsView'
import { QueueWaitNote } from './QueueWaitNote'
import { hasSeveralAttempts } from './attempts'

const RUN_REFRESH_MS = 3_000

const refreshUntilEnded = (query: { state: { data?: WorkflowExecutionDetailResponse } }) =>
  query.state.data?.status === 'Running' ? RUN_REFRESH_MS : false

interface ExecutionDetailsProps {
  automationId: string
  executionId: string
}

type LogLevelFilter = 'all' | 'debug' | 'info' | 'warning' | 'error'

export function ExecutionDetails({ automationId, executionId }: ExecutionDetailsProps) {
  const executionQuery = useQuery({
    queryKey: queryKeys.automationExecution(automationId, executionId),
    queryFn: () => apiClient.automations.getExecution(automationId, executionId),
    refetchInterval: refreshUntilEnded,
  })

  return <ExecutionDetailView query={executionQuery} />
}

interface ExecutionDetailsByWorkflowProps {
  workflowId: string
  executionId: string
}

export function ExecutionDetailsByWorkflow({ workflowId, executionId }: ExecutionDetailsByWorkflowProps) {
  const executionQuery = useQuery({
    queryKey: queryKeys.workflowExecution(workflowId, executionId),
    queryFn: () => apiClient.workflows.getExecution(workflowId, executionId),
    refetchInterval: refreshUntilEnded,
  })

  return <ExecutionDetailView query={executionQuery} />
}

interface ExecutionDetailViewProps {
  query: ReturnType<typeof useQuery<WorkflowExecutionDetailResponse>>
}

function ExecutionDetailView({ query: executionQuery }: ExecutionDetailViewProps) {
  const [filter, setFilter] = useState<LogLevelFilter>('all')
  const [stepsFilter, setStepsFilter] = useState<'all' | 'errors'>('all')
  const [tab, setTab] = useState<'canvas' | 'steps' | 'logs'>('canvas')

  const filteredEntries = useMemo(() => {
    const entries = executionQuery.data?.entries ?? []
    return filter === 'all' ? entries : entries.filter(e => e.level.toLowerCase() === filter)
  }, [executionQuery.data, filter])

  if (executionQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (executionQuery.isError) {
    return (
      <Alert severity="error" sx={{ m: 2 }}>
        {(executionQuery.error as Error).message}
      </Alert>
    )
  }

  const execution = executionQuery.data!

  return (
    <Box>
      <ExecutionSummary execution={execution} />

      <Divider sx={{ mb: 2 }} />

      <Tabs value={tab} onChange={(_, v) => setTab(v)} sx={{ mb: 2 }}>
        <Tab label="Canvas" value="canvas" />
        <Tab label={`Steps (${execution.steps?.length ?? 0})`} value="steps" />
        <Tab label={`Logs (${execution.entries.length})`} value="logs" />
      </Tabs>

      {tab === 'canvas' && (
        <ExecutionCanvasViewer execution={execution} />
      )}

      {tab === 'steps' && (
        <>
          <Box sx={{ display: 'flex', justifyContent: 'flex-end', mb: 2 }}>
            <ToggleButtonGroup
              size="small"
              value={stepsFilter}
              exclusive
              onChange={(_, v) => v && setStepsFilter(v)}
            >
              <ToggleButton value="all">All steps</ToggleButton>
              <ToggleButton value="errors" color="error">Errors only</ToggleButton>
            </ToggleButtonGroup>
          </Box>
          <ExecutionStepsView workflowId={execution.workflowId} steps={execution.steps ?? []} filter={stepsFilter} severalAttempts={hasSeveralAttempts(execution)} />
        </>
      )}

      {tab === 'logs' && (
        <>
          <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: 2 }}>
            <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
              Logs
            </Typography>
            <ToggleButtonGroup
              size="small"
              value={filter}
              exclusive
              onChange={(_, newFilter) => newFilter && setFilter(newFilter)}
              aria-label="log level filter"
            >
              <ToggleButton value="all">All</ToggleButton>
              <ToggleButton value="debug" color="info">Debug</ToggleButton>
              <ToggleButton value="info" color="primary">Info</ToggleButton>
              <ToggleButton value="warning" color="warning">Warn</ToggleButton>
              <ToggleButton value="error" color="error">Error</ToggleButton>
            </ToggleButtonGroup>
          </Box>

          <ExecutionLogsView workflowId={execution.workflowId} entries={filteredEntries} severalAttempts={hasSeveralAttempts(execution)} />
        </>
      )}
    </Box>
  )
}

function ExecutionSummary({ execution }: { execution: WorkflowExecutionDetailResponse }) {
  return (
    <Box sx={{ mb: 3 }}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="h6" component="h2" sx={{ fontWeight: 700 }}>
          Execution details
        </Typography>
        <StatusPill tone={getWorkflowExecutionStatusTone(execution.status)}>
          {formatWorkflowExecutionStatus(execution.status)}
        </StatusPill>
      </Stack>
      <Typography variant="body2" color="textSecondary">
        Started: <Timestamp value={execution.startedAtUtc} fallback="N/A" />
      </Typography>
      <QueueWaitNote startedAtUtc={execution.startedAtUtc} grantedAtUtc={execution.grantedAtUtc} />
      {execution.durationMs != null && (
        <Typography variant="body2" color="textSecondary">
          Duration: {execution.durationMs.toFixed(0)}ms
        </Typography>
      )}
      {execution.failureReason && (
        <Alert severity="warning" sx={{ mt: 2 }} data-testid="execution-failure-reason">
          {describeExecutionFailureReason(execution.failureReason)}
        </Alert>
      )}
      {execution.errorMessage && (
        <Alert severity="error" sx={{ mt: 2 }}>
          {describeExecutionError(execution.errorMessage)}
        </Alert>
      )}
      {execution.outputsJson && (
        <Box sx={{ mt: 2, p: 1.5, bgcolor: 'surface.inset', borderRadius: 1, border: '1px solid', borderColor: 'divider' }}>
          <Typography variant="caption" sx={{ fontWeight: 700, display: 'block', mb: 0.5 }}>
            Workflow output
          </Typography>
          <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary', wordBreak: 'break-all' }}>
            {execution.outputsJson}
          </Box>
        </Box>
      )}
    </Box>
  )
}
