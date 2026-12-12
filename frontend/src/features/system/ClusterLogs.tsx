import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Accordion, AccordionDetails, AccordionSummary, Alert, Box, Button, CircularProgress, MenuItem, Stack, TextField, Typography } from '@mui/material'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import type { SystemReplicaLogsResponse, SystemStatusReplica } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { formatTimestamp } from '../../lib/formatDate'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'

const LOG_LINES = 200

function selectedReplicaId(picked: string | null, replicas: readonly SystemStatusReplica[]): string | null {
  const fallback = replicas.find((replica) => replica.safeMode === true) ?? replicas[0]
  return picked !== null && replicas.some((replica) => replica.replicaId === picked) ? picked : fallback?.replicaId ?? null
}

function renderLogEntries(lines: SystemReplicaLogsResponse['lines']) {
  if (lines.length === 0) {
    return <Typography variant="body2" color="textSecondary">No log entries captured.</Typography>
  }
  return lines.map((entry, index) => (
    <Box key={`${entry.timestampUtc}-${index}`} sx={{ mb: 0.25 }}>
      <Box component="span" sx={{ opacity: 0.7 }} title={entry.timestampUtc ?? undefined}>{formatTimestamp(entry.timestampUtc, { variant: 'precise', fallback: '' })} </Box>
      <Box component="span" sx={{ fontWeight: 600, mr: 1 }}>[{entry.level}]</Box>
      {entry.message}
      {entry.exception ? <Box sx={{ color: 'errorText.main', mt: 0.25 }}>{entry.exception}</Box> : null}
    </Box>
  ))
}

function renderLogsResult(
  logs: { isError: boolean; error: Error | null; data: SystemReplicaLogsResponse | undefined },
  replicaId: string,
) {
  if (logs.isError) {
    return (
      <Alert severity="error" data-testid="cluster-logs-error">Logs could not be read from {replicaId}: {logs.error?.message}</Alert>
    )
  }
  if (!logs.data) return null
  return (
    <>
      <Typography variant="caption" color="textSecondary">
        Last {logs.data.lines.length} {logs.data.lines.length === 1 ? 'line' : 'lines'} from replica {logs.data.replicaId}
        {logs.data.truncated ? '; older lines are not shown' : ''}. Each replica keeps its own buffer.
      </Typography>
      <Box
        tabIndex={0}
        role="region"
        aria-label={`Logs of ${logs.data.replicaId}`}
        sx={{ bgcolor: 'background.default', border: 1, borderColor: 'divider', borderRadius: 1, p: 1.5, maxHeight: 360, overflow: 'auto', fontFamily: 'monospace', fontSize: '0.8rem', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}
        data-testid="cluster-logs-lines"
      >
        {renderLogEntries(logs.data.lines)}
      </Box>
    </>
  )
}

export function ClusterLogs({ replicas }: { replicas: readonly SystemStatusReplica[] }) {
  const [open, setOpen] = useState(false)
  const [picked, setPicked] = useState<string | null>(null)
  const logsOn = useIsCapabilityOn('diagnosticLogs')
  const replicaId = selectedReplicaId(picked, replicas)

  const logs = useQuery({
    queryKey: queryKeys.systemReplicaLogs(replicaId ?? ''),
    queryFn: ({ signal }) => apiClient.system.getReplicaLogs(replicaId ?? '', LOG_LINES, signal),
    enabled: logsOn && open && replicaId !== null,
    staleTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  })

  return (
    <Accordion
      variant="outlined"
      disableGutters
      expanded={open}
      onChange={(_, expanded) => setOpen(expanded)}
      slotProps={{ transition: { unmountOnExit: true } }}
      sx={{ '&::before': { display: 'none' } }}
      data-testid="cluster-logs"
    >
      <AccordionSummary expandIcon={<ExpandMoreIcon />} aria-controls="cluster-logs-body" id="cluster-logs-header">
        <Typography variant="subtitle1" component="h3" sx={{ fontWeight: 700 }}>Logs</Typography>
      </AccordionSummary>
      <AccordionDetails id="cluster-logs-body">
        {!logsOn ? (
          <CapabilitySwitchedOffNotice />
        ) : replicaId === null ? (
          <Typography color="textSecondary">No replica is running, so there are no logs to read.</Typography>
        ) : (
          <Stack spacing={1.5}>
            <Stack direction="row" sx={{ gap: 1.5, alignItems: 'center', flexWrap: 'wrap' }}>
              <TextField
                select
                size="small"
                label="Replica"
                value={replicaId}
                onChange={(event) => setPicked(event.target.value)}
                sx={{ minWidth: { xs: 0, sm: 240 }, flex: { xs: '1 1 100%', sm: '0 1 auto' } }}
              >
                {replicas.map((replica) => <MenuItem key={replica.replicaId} value={replica.replicaId}>{replica.replicaId}</MenuItem>)}
              </TextField>
              <Button variant="outlined" size="small" disabled={logs.isFetching} onClick={() => void logs.refetch()}>Refresh</Button>
              {logs.isFetching ? (
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center', color: 'text.secondary' }} role="status">
                  <CircularProgress size={20} color="inherit" aria-hidden />
                  <Typography variant="body2">Loading logs…</Typography>
                </Stack>
              ) : null}
            </Stack>
            {renderLogsResult(logs, replicaId)}
          </Stack>
        )}
      </AccordionDetails>
    </Accordion>
  )
}
