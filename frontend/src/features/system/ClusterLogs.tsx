import { useQuery } from '@tanstack/react-query'
import { Alert, Box, Button, CircularProgress, Stack, Typography } from '@mui/material'
import type { SystemReplicaLogsResponse } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { formatTimestamp } from '../../lib/formatDate'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { replicaErrorMessage } from './replicaErrors'

const LOG_LINES = 200

function LogEntries({ lines }: { lines: SystemReplicaLogsResponse['lines'] }) {
  if (lines.length === 0) {
    return <Typography variant="body2" color="textSecondary">No log entries captured.</Typography>
  }
  return lines.map((entry, index) => (
    <Box key={`${entry.timestampUtc}-${index}`} sx={{ mb: 0.25 }}>
      <Box component="span" sx={{ opacity: 0.7 }} title={entry.timestampUtc}>{formatTimestamp(entry.timestampUtc, { variant: 'precise' })} </Box>
      <Box component="span" sx={{ fontWeight: 600, mr: 1 }}>[{entry.level}]</Box>
      {entry.message}
      {entry.exception ? <Box sx={{ color: 'errorText.main', mt: 0.25 }}>{entry.exception}</Box> : null}
    </Box>
  ))
}

function LogLines({ logs }: { logs: SystemReplicaLogsResponse }) {
  return (
    <>
      <Typography variant="caption" color="textSecondary">
        Last {logs.lines.length} {logs.lines.length === 1 ? 'line' : 'lines'}{logs.truncated ? '; older lines are not shown' : ''}
      </Typography>
      <Box
        tabIndex={0}
        role="region"
        aria-label={`Logs of ${logs.replicaId}`}
        sx={{ bgcolor: 'background.default', border: 1, borderColor: 'divider', borderRadius: 1, p: 1.5, maxHeight: 360, overflow: 'auto', fontFamily: 'monospace', fontSize: '0.8rem', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}
        data-testid="cluster-logs-lines"
      >
        <LogEntries lines={logs.lines} />
      </Box>
    </>
  )
}

export function ClusterLogs({ replicaId }: { replicaId: string }) {
  const logsOn = useIsCapabilityOn('diagnosticLogs')
  const logs = useQuery({
    queryKey: queryKeys.systemReplicaLogs(replicaId),
    queryFn: ({ signal }) => apiClient.system.getReplicaLogs(replicaId, LOG_LINES, signal),
    enabled: logsOn,
    staleTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    retry: false,
  })

  if (!logsOn) return <CapabilitySwitchedOffNotice />
  return (
    <Stack spacing={1.5}>
      <Stack direction="row" sx={{ gap: 1.5, alignItems: 'center', flexWrap: 'wrap' }}>
        <Button variant="outlined" size="small" disabled={logs.isFetching} onClick={() => void logs.refetch()}>Refresh</Button>
        {logs.isFetching ? (
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', color: 'text.secondary' }} role="status">
            <CircularProgress size={20} color="inherit" aria-hidden />
            <Typography variant="body2">Loading logs…</Typography>
          </Stack>
        ) : null}
      </Stack>
      {logs.error ? (
        <Alert severity="error" data-testid="cluster-logs-error">The logs could not be read: {replicaErrorMessage(logs.error)}</Alert>
      ) : logs.data ? <LogLines logs={logs.data} /> : null}
    </Stack>
  )
}
