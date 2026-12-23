import { useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import FilterAltIcon from '@mui/icons-material/FilterAlt'
import ClearIcon from '@mui/icons-material/Clear'

import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { usePermissions } from '../../../auth/authStore'
import {
  type WorkflowExecutionStateStatus,
  workflowExecutionStateStatusSchema,
} from '../../../../contracts/automationContracts'
import { PageTabs } from '../../../layout/PageTabs'
import { WORKFLOW_TABS } from '../../../layout/pageTabsConfig'
import { Timestamp } from '../../../../lib/Timestamp'
import { formatTimestamp } from '../../../../lib/formatDate'
import { PageHeader } from '../../../../components/PageHeader'
import { executionPath, LIVE_EXECUTION_STATUSES, TERMINAL_EXECUTION_STATUSES, versionText } from './pluginRuns'

const ALL_STATUSES: readonly WorkflowExecutionStateStatus[] = workflowExecutionStateStatusSchema.options

function statusColor(status: WorkflowExecutionStateStatus): 'default' | 'primary' | 'success' | 'error' | 'warning' | 'info' {
  switch (status) {
    case 'Running': return 'primary'
    case 'Sleeping': return 'info'
    case 'Waiting': return 'info'
    case 'Suspended': return 'warning'
    case 'Completed': return 'success'
    case 'Failed': return 'error'
    default: return 'default'
  }
}

interface ExecutionFilter {
  statuses: WorkflowExecutionStateStatus[]
  workflowId: string
  pluginTypeId: string
  fromDate: string
  toDate: string
}

function filterOf(params: URLSearchParams): ExecutionFilter {
  return {
    statuses: params.getAll('status').flatMap((value) => {
      const parsed = workflowExecutionStateStatusSchema.safeParse(value)
      return parsed.success ? [parsed.data] : []
    }),
    workflowId: params.get('workflowId') ?? '',
    pluginTypeId: params.get('pluginTypeId') ?? '',
    fromDate: params.get('from') ?? '',
    toDate: params.get('to') ?? '',
  }
}

function paramsOf(filter: ExecutionFilter): URLSearchParams {
  const params = new URLSearchParams()
  for (const status of filter.statuses) params.append('status', status)
  if (filter.workflowId.trim()) params.set('workflowId', filter.workflowId.trim())
  if (filter.pluginTypeId.trim()) params.set('pluginTypeId', filter.pluginTypeId.trim())
  if (filter.fromDate) params.set('from', filter.fromDate)
  if (filter.toDate) params.set('to', filter.toDate)
  return params
}

function unappliedFilters(filter: ExecutionFilter, applied: readonly string[] | null): string[] {
  const asked = [
    ...(filter.pluginTypeId ? ['pluginTypeId'] : []),
    ...(filter.statuses.length > 1 ? ['status'] : []),
  ]
  return asked.filter((name) => !(applied ?? []).includes(name))
}

function unappliedText(names: readonly string[]): string {
  const parts = names.map((name) => (name === 'pluginTypeId' ? 'by plugin' : 'by several statuses at once'))
  return parts.join(' or ')
}

export function ExecutionListPage() {
  const [searchParams] = useSearchParams()
  return <ExecutionList key={searchParams.toString()} />
}

function ExecutionList() {
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const canManage = permissions.includes('audit.view')
  const canCancel = permissions.includes('home.manage')

  const [searchParams, setSearchParams] = useSearchParams()
  const active = filterOf(searchParams)
  const [draft, setDraft] = useState<ExecutionFilter>(active)
  const [page, setPage] = useState(1)
  const [cancelError, setCancelError] = useState<string | null>(null)

  const executionsQuery = useQuery({
    queryKey: queryKeys.workflowExecutionStates({ ...active, page }),
    queryFn: ({ signal }) =>
      apiClient.workflowExecutions.list(
        {
          statuses: active.statuses,
          workflowId: active.workflowId || undefined,
          pluginTypeId: active.pluginTypeId || undefined,
          fromUtc: active.fromDate ? new Date(active.fromDate + 'T00:00:00').toISOString() : undefined,
          toUtc: active.toDate ? new Date(active.toDate + 'T23:59:59').toISOString() : undefined,
          page,
          pageSize: 50,
        },
        signal,
      ),
    enabled: canManage,
  })

  const cancelMutation = useMutation({
    mutationFn: (executionId: string) => apiClient.workflowExecutions.cancel(executionId),
    onSuccess: () => {
      setCancelError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflowExecutionStates() })
    },
    onError: (err: unknown) => {
      setCancelError(err instanceof Error ? err.message : 'The run could not be cancelled. It may have ended already.')
    },
  })

  const applyFilter = (filter: ExecutionFilter) => {
    setDraft(filter)
    setSearchParams(paramsOf(filter))
    setPage(1)
  }

  const listed = executionsQuery.data
  const unapplied = listed ? unappliedFilters(active, listed.appliedFilters) : []
  const executions = listed && unapplied.length === 0 ? listed.executions : null

  const handleClearFilter = () => {
    applyFilter({ statuses: [], workflowId: '', pluginTypeId: '', fromDate: '', toDate: '' })
  }

  const columnCount = canCancel ? 8 : 7

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
        <Typography color="errorText">
          You do not have permission to view the admin workflow executions page.
          This page requires the <strong>audit.view</strong> permission (Administrator level).
          To view your own workflow execution history, open a workflow in the Automations section.
        </Typography>
      </Box>
    )
  }

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WORKFLOW_TABS} ariaLabel="Workflows sections" />
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Workflow executions"
          subtitle="Run history for all workflows. This is live operational state, not a backup."
        />
      </Box>

      <Paper variant="outlined" sx={{ p: 2, mb: 2 }}>
        <Stack
          direction={{ xs: 'column', sm: 'row' }}
          spacing={2}
          useFlexGap
          sx={{ alignItems: { sm: 'center' }, flexWrap: { sm: 'wrap' } }}
        >
          <FormControl size="small" sx={{ minWidth: 200 }}>
            <InputLabel id="execution-status-label" shrink>Statuses</InputLabel>
            <Select
              labelId="execution-status-label"
              label="Statuses"
              multiple
              displayEmpty
              notched
              value={draft.statuses}
              onChange={(e) => {
                const value = e.target.value
                const picked = typeof value === 'string' ? value.split(',') : value
                setDraft({ ...draft, statuses: ALL_STATUSES.filter((s) => picked.includes(s)) })
              }}
              renderValue={(selected) => (selected.length === 0 ? 'All statuses' : selected.join(', '))}
            >
              {ALL_STATUSES.map((s) => (
                <MenuItem key={s} value={s}>
                  <Checkbox size="small" checked={draft.statuses.includes(s)} />
                  {s}
                </MenuItem>
              ))}
            </Select>
          </FormControl>

          <Button
            size="small"
            sx={{ whiteSpace: 'nowrap' }}
            onClick={() => applyFilter({ ...draft, statuses: [...LIVE_EXECUTION_STATUSES] })}
          >
            Live only
          </Button>

          <TextField
            label="Workflow ID"
            size="small"
            value={draft.workflowId}
            onChange={(e) => setDraft({ ...draft, workflowId: e.target.value })}
            sx={{ minWidth: 280 }}
          />

          <TextField
            label="Plugin type"
            size="small"
            value={draft.pluginTypeId}
            onChange={(e) => setDraft({ ...draft, pluginTypeId: e.target.value })}
            sx={{ minWidth: 200 }}
          />

          <TextField
            label="From date"
            type="date"
            size="small"
            value={draft.fromDate}
            onChange={(e) => setDraft({ ...draft, fromDate: e.target.value })}
            slotProps={{ inputLabel: { shrink: true } }}
          />

          <TextField
            label="To date"
            type="date"
            size="small"
            value={draft.toDate}
            onChange={(e) => setDraft({ ...draft, toDate: e.target.value })}
            slotProps={{ inputLabel: { shrink: true } }}
          />

          <Button
            variant="contained"
            startIcon={<FilterAltIcon />}
            onClick={() => applyFilter(draft)}
            size="small"
          >
            Apply
          </Button>
          <Button
            variant="outlined"
            startIcon={<ClearIcon />}
            onClick={handleClearFilter}
            size="small"
          >
            Clear
          </Button>
        </Stack>
      </Paper>

      {unapplied.length > 0 && (
        <Alert severity="warning" sx={{ mb: 2 }} data-testid="filter-not-applied">
          The replica that answered did not filter {unappliedText(unapplied)}, so its list is not shown. Try again once
          every replica runs the same build.
        </Alert>
      )}

      {active.pluginTypeId && executions && (
        <Alert severity="info" sx={{ mb: 2 }} data-testid="plugin-runs-scope">
          Runs that use the workflow blocks of plugin <strong>{active.pluginTypeId}</strong>, counted as its
          uninstall counts them: live runs pinned to a version that holds one of its blocks, or calls a workflow that
          does. A cancelled run stops at its next step; a block that ignores cancellation runs until it returns.
        </Alert>
      )}

      {cancelError && (
        <Alert severity="error" sx={{ mb: 2 }} onClose={() => setCancelError(null)}>
          {cancelError}
        </Alert>
      )}

      {executionsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress />
        </Box>
      )}

      {executionsQuery.isError && (
        <Typography color="errorText">Failed to load executions. Please try again.</Typography>
      )}

      {executions && (
        <>
          <TableContainer component={Paper} variant="outlined">
            <Table size="small">
              <TableHead>
                <TableRow>
                  <TableCell>Status</TableCell>
                  <TableCell>Execution ID</TableCell>
                  <TableCell>Workflow ID</TableCell>
                  <TableCell>Version</TableCell>
                  <TableCell>Trigger</TableCell>
                  <TableCell>Started</TableCell>
                  <TableCell>Last transition</TableCell>
                  {canCancel && <TableCell align="right">Actions</TableCell>}
                </TableRow>
              </TableHead>
              <TableBody>
                {executions.length === 0 && (
                  <TableRow>
                    <TableCell colSpan={columnCount} align="center">
                      <Typography variant="body2" color="textSecondary">
                        No executions found.
                      </Typography>
                    </TableCell>
                  </TableRow>
                )}
                {executions.map((row) => (
                  <TableRow
                    key={row.executionId}
                    hover
                    sx={{ cursor: 'pointer' }}
                    onClick={() => navigate(executionPath(row.executionId))}
                  >
                    <TableCell>
                      <Chip label={row.status} size="small" color={statusColor(row.status)} />
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: '0.75rem' }}>
                      {row.executionId.slice(0, 8)}…
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace', fontSize: '0.75rem' }}>
                      {row.workflowId.slice(0, 8)}…
                    </TableCell>
                    <TableCell>{versionText(row.workflowVersion)}</TableCell>
                    <TableCell>{row.triggerSource ?? '—'}</TableCell>
                    <TableCell><Timestamp value={row.startedAtUtc} fallback="Not reported" /></TableCell>
                    <TableCell><Timestamp value={row.lastTransitionUtc} fallback="Not reported" /></TableCell>
                    {canCancel && (
                      <TableCell align="right">
                        {!TERMINAL_EXECUTION_STATUSES.includes(row.status) && (
                          <Button
                            size="small"
                            color="error"
                            disabled={cancelMutation.isPending && cancelMutation.variables === row.executionId}
                            aria-label={`Cancel the run of workflow ${row.workflowId.slice(0, 8)} started ${formatTimestamp(row.startedAtUtc)}`}
                            onClick={(event) => {
                              event.stopPropagation()
                              cancelMutation.mutate(row.executionId)
                            }}
                          >
                            Cancel
                          </Button>
                        )}
                      </TableCell>
                    )}
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </TableContainer>

          <Stack
            direction="row"
            spacing={2}
            sx={{ justifyContent: 'flex-end', mt: 2 }}
          >
            <Button disabled={page <= 1} onClick={() => setPage((p) => p - 1)} size="small">
              Previous
            </Button>
            <Typography variant="body2" sx={{ alignSelf: 'center' }}>
              Page {page}
            </Typography>
            <Button
              disabled={executions.length < 50}
              onClick={() => setPage((p) => p + 1)}
              size="small"
            >
              Next
            </Button>
          </Stack>
        </>
      )}
    </Box>
  )
}
