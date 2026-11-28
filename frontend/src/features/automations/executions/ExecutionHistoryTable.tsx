import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import IconButton from '@mui/material/IconButton'
import FormControlLabel from '@mui/material/FormControlLabel'
import Switch from '@mui/material/Switch'
import Pagination from '@mui/material/Pagination'
import VisibilityIcon from '@mui/icons-material/Visibility'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { StatusPill } from '../../ui/StatusPill'
import { formatWorkflowExecutionStatus, getWorkflowExecutionStatusTone } from '../../ui/statusTone'
import { describeExecutionFailureReason } from './executionFailureReason'
import { Timestamp } from '../../../lib/Timestamp'

const PAGE_SIZE = 50

interface ExecutionHistoryTableProps {
  automationId: string
  onSelectExecution: (executionId: string) => void
}

export function ExecutionHistoryTable({ automationId, onSelectExecution }: ExecutionHistoryTableProps) {
  const [hasErrors, setHasErrors] = useState(false)
  const [page, setPage] = useState(1)

  const skip = (page - 1) * PAGE_SIZE

  const executionsQuery = useQuery({
    queryKey: [...queryKeys.automationExecutions(automationId), { hasErrors, skip, take: PAGE_SIZE }],
    queryFn: () => apiClient.automations.getExecutions(automationId, hasErrors || undefined, undefined, skip, PAGE_SIZE),
  })

  const handleHasErrorsChange = (value: boolean) => {
    setHasErrors(value)
    setPage(1)
  }

  if (executionsQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (executionsQuery.isError) {
    return (
      <Alert severity="error" sx={{ m: 2 }}>
        {(executionsQuery.error as Error).message}
      </Alert>
    )
  }

  const pagedResult = executionsQuery.data
  const executions = pagedResult?.items ?? []
  const totalCount = pagedResult?.totalCount ?? 0
  const pageCount = Math.max(1, Math.ceil(totalCount / PAGE_SIZE))

  return (
    <Box>
      <Box sx={{ px: 2, pb: 2, display: 'flex', justifyContent: 'flex-end', gap: 2, alignItems: 'center' }}>
        {totalCount > 0 && (
          <Typography variant="body2" color="textSecondary">
            {totalCount} total
          </Typography>
        )}
        <FormControlLabel
          control={
            <Switch
              size="small"
              checked={hasErrors}
              onChange={(e) => handleHasErrorsChange(e.target.checked)}
            />
          }
          label={<Typography variant="body2">Errors only</Typography>}
        />
      </Box>
      {executions.length === 0 ? (
        <Box sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body2" color="textSecondary">
            {hasErrors ? 'No executions with errors found.' : 'No execution history found for this automation.'}
          </Typography>
        </Box>
      ) : (
        <>
          <TableContainer data-testid="execution-history-table">
            <Table size="small">
              <TableHead>
                <TableRow>
                  <TableCell>Status</TableCell>
                  <TableCell>Trigger</TableCell>
                  <TableCell>Started</TableCell>
                  <TableCell>Duration</TableCell>
                  <TableCell align="right">Actions</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {executions.map((execution) => (
                  <TableRow key={execution.id} hover data-testid="execution-row" data-status={execution.status}>
                    <TableCell>
                      <StatusPill tone={getWorkflowExecutionStatusTone(execution.status)}>
                        {formatWorkflowExecutionStatus(execution.status)}
                      </StatusPill>
                      {execution.failureReason && (
                        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }} data-testid="execution-failure-reason">
                          {describeExecutionFailureReason(execution.failureReason)}
                        </Typography>
                      )}
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                        {execution.triggerId ? 'Automation trigger' : 'Manual / other'}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Timestamp value={execution.startedAtUtc} fallback="-" />
                    </TableCell>
                    <TableCell>
                      {execution.durationMs ? `${execution.durationMs}ms` : '-'}
                    </TableCell>
                    <TableCell align="right">
                      <IconButton
                        size="small"
                        onClick={() => onSelectExecution(execution.id)}
                        title="View details"
                        data-testid="execution-view-button"
                      >
                        <VisibilityIcon fontSize="small" />
                      </IconButton>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
          {pageCount > 1 && (
            <Box sx={{ display: 'flex', justifyContent: 'center', p: 2 }}>
              <Pagination
                count={pageCount}
                page={page}
                onChange={(_, value) => setPage(value)}
                size="small"
              />
            </Box>
          )}
        </>
      )}
    </Box>
  )
}

interface ExecutionHistoryTableByWorkflowProps {
  workflowId: string
  onSelectExecution: (executionId: string) => void
}

export function ExecutionHistoryTableByWorkflow({ workflowId, onSelectExecution }: ExecutionHistoryTableByWorkflowProps) {
  const [hasErrors, setHasErrors] = useState(false)
  const [page, setPage] = useState(1)

  const skip = (page - 1) * PAGE_SIZE

  const executionsQuery = useQuery({
    queryKey: [...queryKeys.workflowExecutions(workflowId), { hasErrors, skip, take: PAGE_SIZE }],
    queryFn: () => apiClient.workflows.getExecutions(workflowId, hasErrors || undefined, undefined, skip, PAGE_SIZE),
  })

  const handleHasErrorsChange = (value: boolean) => {
    setHasErrors(value)
    setPage(1)
  }

  if (executionsQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (executionsQuery.isError) {
    return (
      <Alert severity="error" sx={{ m: 2 }}>
        {(executionsQuery.error as Error).message}
      </Alert>
    )
  }

  const pagedResult = executionsQuery.data
  const executions = pagedResult?.items ?? []
  const totalCount = pagedResult?.totalCount ?? 0
  const pageCount = Math.max(1, Math.ceil(totalCount / PAGE_SIZE))

  return (
    <Box>
      <Box sx={{ px: 2, pb: 2, display: 'flex', justifyContent: 'flex-end', gap: 2, alignItems: 'center' }}>
        {totalCount > 0 && (
          <Typography variant="body2" color="textSecondary">
            {totalCount} total
          </Typography>
        )}
        <FormControlLabel
          control={
            <Switch
              size="small"
              checked={hasErrors}
              onChange={(e) => handleHasErrorsChange(e.target.checked)}
            />
          }
          label={<Typography variant="body2">Errors only</Typography>}
        />
      </Box>
      {executions.length === 0 ? (
        <Box sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body2" color="textSecondary">
            {hasErrors ? 'No executions with errors found.' : 'No execution history found for this workflow.'}
          </Typography>
        </Box>
      ) : (
        <>
          <TableContainer>
            <Table size="small">
              <TableHead>
                <TableRow>
                  <TableCell>Status</TableCell>
                  <TableCell>Trigger</TableCell>
                  <TableCell>Started</TableCell>
                  <TableCell>Duration</TableCell>
                  <TableCell align="right">Actions</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {executions.map((execution) => (
                  <TableRow key={execution.id} hover data-testid="execution-row" data-status={execution.status}>
                    <TableCell>
                      <StatusPill tone={getWorkflowExecutionStatusTone(execution.status)}>
                        {formatWorkflowExecutionStatus(execution.status)}
                      </StatusPill>
                      {execution.failureReason && (
                        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }} data-testid="execution-failure-reason">
                          {describeExecutionFailureReason(execution.failureReason)}
                        </Typography>
                      )}
                    </TableCell>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                        {execution.triggerId ? 'Automation trigger' : 'Manual / other'}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Timestamp value={execution.startedAtUtc} fallback="-" />
                    </TableCell>
                    <TableCell>
                      {execution.durationMs ? `${execution.durationMs}ms` : '-'}
                    </TableCell>
                    <TableCell align="right">
                      <IconButton
                        size="small"
                        onClick={() => onSelectExecution(execution.id)}
                        title="View details"
                      >
                        <VisibilityIcon fontSize="small" />
                      </IconButton>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>
          {pageCount > 1 && (
            <Box sx={{ display: 'flex', justifyContent: 'center', p: 2 }}>
              <Pagination
                count={pageCount}
                page={page}
                onChange={(_, value) => setPage(value)}
                size="small"
              />
            </Box>
          )}
        </>
      )}
    </Box>
  )
}
