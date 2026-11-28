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
import Accordion from '@mui/material/Accordion'
import AccordionSummary from '@mui/material/AccordionSummary'
import AccordionDetails from '@mui/material/AccordionDetails'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import Chip from '@mui/material/Chip'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import ErrorIcon from '@mui/icons-material/Error'
import RemoveCircleIcon from '@mui/icons-material/RemoveCircle'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { StatusPill } from '../../ui/StatusPill'
import { formatWorkflowExecutionStatus, getWorkflowExecutionStatusTone } from '../../ui/statusTone'
import { ExecutionCanvasViewer } from './ExecutionCanvasViewer'
import type {
  WorkflowExecutionDetailResponse,
  WorkflowExecutionStepResponse,
} from '../../../contracts/automationContracts'
import type { WorkflowExecutionLogEntryResponse } from '../../../contracts/generated/automations'
import { describeExecutionFailureReason } from './executionFailureReason'
import { Timestamp } from '../../../lib/Timestamp'
import { pluralize } from '../../../lib/plural'

interface ExecutionDetailsProps {
  automationId: string
  executionId: string
}

type LogLevelFilter = 'all' | 'debug' | 'info' | 'warning' | 'error'

export function ExecutionDetails({ automationId, executionId }: ExecutionDetailsProps) {
  const executionQuery = useQuery({
    queryKey: queryKeys.automationExecution(automationId, executionId),
    queryFn: () => apiClient.automations.getExecution(automationId, executionId),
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

  const logsByNode = useMemo(() => {
    if (!executionQuery.data) return []

    const entries = executionQuery.data.entries

    const filteredEntries = filter === 'all'
      ? entries
      : entries.filter(e => e.level.toLowerCase() === filter)

    const groups: Record<string, WorkflowExecutionLogEntryResponse[]> = {}
    
    filteredEntries.forEach(entry => {
      const groupKey = entry.nodeId || 'system'
      if (!groups[groupKey]) {
        groups[groupKey] = []
      }
      groups[groupKey].push(entry)
    })

    return Object.entries(groups).map(([nodeId, entries]) => ({
      nodeId,
      blockTypeId: entries[0].blockTypeId,
      entries
    }))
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
          <ExecutionStepsView steps={execution.steps ?? []} filter={stepsFilter} />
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

          {logsByNode.length === 0 ? (
            <Box sx={{ p: 4, textAlign: 'center', bgcolor: 'surface.inset', borderRadius: 1 }}>
              <Typography variant="body2" color="textSecondary">
                No logs found for the selected filter.
              </Typography>
            </Box>
          ) : (
            <Stack spacing={1}>
              {logsByNode.map(group => (
                <Accordion key={group.nodeId} defaultExpanded variant="outlined">
                  <AccordionSummary expandIcon={<ExpandMoreIcon />}>
                    <Box sx={{ display: 'flex', alignItems: 'center', gap: 2, width: '100%' }}>
                      <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
                        Node: {group.nodeId}
                      </Typography>
                      <Chip label={group.blockTypeId} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
                      <Typography variant="caption" color="textSecondary" sx={{ ml: 'auto', mr: 2 }}>
                        {pluralize(group.entries.length, 'entry', 'entries')}
                      </Typography>
                    </Box>
                  </AccordionSummary>
                  <AccordionDetails sx={{ p: 0 }}>
                    <Box sx={{ bgcolor: 'surface.inset', p: 1 }}>
                      {group.entries.map(entry => (
                        <LogEntryItem key={entry.id} entry={entry} />
                      ))}
                    </Box>
                  </AccordionDetails>
                </Accordion>
              ))}
            </Stack>
          )}
        </>
      )}
    </Box>
  )
}

function ExecutionSummary({ execution }: { execution: WorkflowExecutionDetailResponse }) {
  return (
    <Box sx={{ mb: 3 }}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center', mb: 1 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>
          Execution details
        </Typography>
        <StatusPill tone={getWorkflowExecutionStatusTone(execution.status)}>
          {formatWorkflowExecutionStatus(execution.status)}
        </StatusPill>
      </Stack>
      <Typography variant="body2" color="textSecondary">
        Started: <Timestamp value={execution.startedAtUtc} fallback="N/A" />
      </Typography>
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
          {execution.errorMessage}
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

function ExecutionStepItem({ step }: { step: WorkflowExecutionStepResponse }) {
  const [expanded, setExpanded] = useState(false)

  const statusIcon = useMemo(() => {
    switch (step.status) {
      case 'Succeeded': return <CheckCircleIcon fontSize="small" sx={{ color: 'success.main' }} />
      case 'Failed': return <ErrorIcon fontSize="small" sx={{ color: 'error.main' }} />
      default: return <RemoveCircleIcon fontSize="small" sx={{ color: 'text.disabled' }} />
    }
  }, [step.status])

  const borderColor = step.status === 'Succeeded' ? 'success.main' : step.status === 'Failed' ? 'error.main' : 'grey.400'

  const errorData = useMemo(() => {
    if (!step.errorJson) return null
    try {
      return JSON.parse(step.errorJson) as {
        type: string
        message: string
        caughtBy: 'TryCatch' | 'errorPolicy' | null
        policy: string
        timestampUtc: string
      }
    } catch {
      return null
    }
  }, [step.errorJson])

  const hasDetails = !!(step.inputsJson || step.outputsJson || step.errorStackTrace || errorData)

  return (
    <Box sx={{
      border: '1px solid',
      borderColor: 'divider',
      borderLeft: '4px solid',
      borderLeftColor: borderColor,
      borderRadius: 1,
      p: 1.5,
    }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {statusIcon}
        <Typography variant="body2" sx={{ fontWeight: 600, flex: 1 }}>
          {step.nodeType}
        </Typography>
        {errorData && (
          <Chip
            label="Error"
            size="small"
            color="error"
            sx={{ height: 20, fontSize: '0.65rem', fontWeight: 700 }}
          />
        )}
        <Chip label={`#${step.sortOrder + 1}`} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
        <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
          {step.durationMs}ms
        </Typography>
      </Box>

      <Typography variant="caption" color="textDisabled" sx={{ ml: 4, fontFamily: 'monospace', display: 'block' }}>
        node: {step.nodeId}
      </Typography>

      {step.errorMessage && !errorData && (
        <Alert severity="error" sx={{ mt: 1, py: 0, fontSize: '0.8rem' }}>
          {step.errorMessage}
        </Alert>
      )}

      {errorData && (
        <Box sx={{ mt: 1, ml: 4 }}>
          <Stack direction="row" spacing={1} sx={{ mb: 0.5, flexWrap: 'wrap', gap: 0.5 }}>
            {errorData.caughtBy === 'TryCatch' && (
              <Chip label="Caught by TryCatch" size="small" color="info" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
            {errorData.caughtBy === 'errorPolicy' && (
              <Chip label={`Caught by policy: ${errorData.policy}`} size="small" color="warning" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
            {!errorData.caughtBy && (
              <Chip label="Failed workflow" size="small" color="error" variant="outlined" sx={{ height: 18, fontSize: '0.6rem' }} />
            )}
          </Stack>
          <Typography variant="caption" color="errorText" sx={{ fontWeight: 600, display: 'block' }}>
            [{errorData.type}] {errorData.message}
          </Typography>
        </Box>
      )}

      {hasDetails && (
        <Typography
          variant="caption"
          color="primary"
          sx={{ cursor: 'pointer', mt: 0.5, display: 'inline-block', ml: 4 }}
          onClick={() => setExpanded(!expanded)}
        >
          {expanded ? 'Hide details' : 'Show details'}
        </Typography>
      )}

      {expanded && (
        <Box sx={{ mt: 1, ml: 4, p: 1, bgcolor: 'surface.inset', borderRadius: 1, border: '1px solid', borderColor: 'divider' }}>
          {errorData && (
            <Box sx={{ mb: 1 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Error details:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'errorText.main', wordBreak: 'break-all' }}>
                {JSON.stringify(errorData, null, 2)}
              </Box>
            </Box>
          )}
          {step.inputsJson && (
            <Box sx={{ mb: step.outputsJson || step.errorStackTrace ? 1 : 0 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Inputs:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary', wordBreak: 'break-all' }}>
                {step.inputsJson}
              </Box>
            </Box>
          )}
          {step.outputsJson && (
            <Box sx={{ mb: step.errorStackTrace ? 1 : 0 }}>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Outputs:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary', wordBreak: 'break-all' }}>
                {step.outputsJson}
              </Box>
            </Box>
          )}
          {step.errorStackTrace && (
            <Box>
              <Typography variant="caption" sx={{ fontWeight: 700, display: 'block', color: 'errorText.main' }}>Stack trace:</Typography>
              <Box component="pre" sx={{ m: 0, fontSize: '0.7rem', whiteSpace: 'pre-wrap', color: 'errorText.main', wordBreak: 'break-all' }}>
                {step.errorStackTrace}
              </Box>
            </Box>
          )}
        </Box>
      )}
    </Box>
  )
}

function ExecutionStepsView({ steps, filter }: { steps: WorkflowExecutionStepResponse[], filter: 'all' | 'errors' }) {
  const filteredSteps = useMemo(() => {
    if (filter === 'all') return steps
    return steps.filter(s => !!s.errorJson)
  }, [steps, filter])

  if (steps.length === 0) {
    return (
      <Box sx={{ p: 4, textAlign: 'center', bgcolor: 'surface.inset', borderRadius: 1 }}>
        <Typography variant="body2" color="textSecondary">
          No step trace available. Steps are recorded based on the configured TraceMode.
        </Typography>
      </Box>
    )
  }

  if (filteredSteps.length === 0 && filter === 'errors') {
    return (
      <Box sx={{ p: 4, textAlign: 'center', bgcolor: 'surface.inset', borderRadius: 1 }}>
        <Typography variant="body2" color="textSecondary">
          No steps with errors found in this execution.
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={1}>
      {filteredSteps.map(step => (
        <ExecutionStepItem key={step.id} step={step} />
      ))}
    </Stack>
  )
}

function LogEntryItem({ entry }: { entry: WorkflowExecutionLogEntryResponse }) {
  const [expanded, setExpanded] = useState(false)

  const levelColor = useMemo(() => {
    switch (entry.level.toLowerCase()) {
      case 'debug': return 'info.main'
      case 'info': return 'primary.main'
      case 'warning': return 'warning.main'
      case 'error': return 'error.main'
      default: return 'text.primary'
    }
  }, [entry.level])

  const callStack = useMemo(() => {
    if (!entry.callStackJson) return null
    try {
      return JSON.parse(entry.callStackJson) as string[]
    } catch {
      return null
    }
  }, [entry.callStackJson])

  return (
    <Box sx={{ 
      py: 0.5, 
      px: 1, 
      borderLeft: '3px solid', 
      borderColor: levelColor,
      mb: 0.5,
      bgcolor: 'background.paper',
      borderRadius: '0 4px 4px 0',
      fontSize: '0.875rem'
    }}>
      <Box sx={{ display: 'flex', gap: 1, alignItems: 'flex-start' }}>
        <Typography variant="caption" color="textDisabled" sx={{ minWidth: 80, fontFamily: 'monospace' }}>
          <Timestamp value={entry.timestamp} variant="trace" fallback="N/A" />
        </Typography>
        <Typography variant="caption" sx={{ fontWeight: 700, color: levelColor, minWidth: 60, textTransform: 'uppercase' }}>
          {entry.level}
        </Typography>
        <Box sx={{ flex: 1 }}>
          <Typography variant="body2" sx={{ wordBreak: 'break-word', whiteSpace: 'pre-wrap' }}>
            {entry.iterationIndex !== null ? `[Loop ${entry.iterationIndex}] ` : ''}
            {entry.message}
          </Typography>
          
          {(entry.dataJson || callStack) && (
            <Typography 
              variant="caption" 
              color="primary" 
              sx={{ cursor: 'pointer', mt: 0.5, display: 'inline-block' }}
              onClick={() => setExpanded(!expanded)}
            >
              {expanded ? 'Show less' : 'Show details'}
            </Typography>
          )}

          {expanded && (
            <Box sx={{ mt: 1, p: 1, bgcolor: 'surface.inset', borderRadius: 1, border: '1px solid', borderColor: 'divider' }}>
              {callStack && (
                <Box sx={{ mb: entry.dataJson ? 1 : 0 }}>
                  <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Call stack:</Typography>
                  <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', color: 'text.secondary' }}>
                    {callStack.map((step, i) => (
                      <div key={i}>{'  '.repeat(i)}↳ {step}</div>
                    ))}
                  </Box>
                </Box>
              )}
              {entry.dataJson && (
                <Box>
                  <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>Data:</Typography>
                  <Box component="pre" sx={{ m: 0, fontSize: '0.75rem', whiteSpace: 'pre-wrap', color: 'text.secondary' }}>
                    {entry.dataJson}
                  </Box>
                </Box>
              )}
            </Box>
          )}
        </Box>
      </Box>
    </Box>
  )
}
