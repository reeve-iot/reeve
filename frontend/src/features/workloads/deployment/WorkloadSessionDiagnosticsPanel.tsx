import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { CopyableSnippet } from '../wizard/CopyableSnippet'
import { Timestamp } from '../../../lib/Timestamp'

export function WorkloadSessionDiagnosticsPanel({ id }: { id: string }) {
  const diagnosticsQuery = useQuery({
    queryKey: workloadQueryKeys.sessionDiagnostics(id),
    queryFn: ({ signal }) => apiClient.workloads.sessionDiagnostics(id, signal),
  })

  const data = diagnosticsQuery.data
  const hasActivity =
    !!data && (!!data.lastAttemptState || !!data.lastDisconnectCause || !!data.lastAttemptAtUtc)

  return (
    <Box data-testid="workload-session-diagnostics-panel">
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Gateway session diagnostics
      </Typography>

      {diagnosticsQuery.isLoading ? (
        <CircularProgress size={16} />
      ) : (
        <Stack spacing={1}>
          {hasActivity ? (
            <Stack spacing={0.5}>
              {data?.lastAttemptState ? (
                <Typography variant="body2" data-testid="workload-session-last-attempt">
                  Last connect attempt: <strong>{data.lastAttemptState}</strong>
                  {data.lastAttemptAtUtc ? <> (<Timestamp value={data.lastAttemptAtUtc} />)</> : ''}
                  {data.lastAttemptDetail ? ` — ${data.lastAttemptDetail}` : ''}
                </Typography>
              ) : null}
              {data?.lastDisconnectCause ? (
                <Typography variant="body2" data-testid="workload-session-last-disconnect">
                  Last disconnect: <strong>{data.lastDisconnectCause}</strong>
                  {data.lastDisconnectAtUtc
                    ? <> (<Timestamp value={data.lastDisconnectAtUtc} />)</>
                    : ''}
                  {data.lastDisconnectDetail ? ` — ${data.lastDisconnectDetail}` : ''}
                </Typography>
              ) : null}
            </Stack>
          ) : (
            <Typography variant="body2" color="textSecondary">
              No gateway session activity has been observed yet for this workload.
            </Typography>
          )}

          {data?.curlProbe ? (
            <Box>
              <Typography variant="caption" color="textSecondary">
                Reproduce the handshake (replace the token placeholder with a rotated token):
              </Typography>
              <CopyableSnippet text={data.curlProbe} label="Copy the probe command" />
            </Box>
          ) : null}
        </Stack>
      )}
    </Box>
  )
}
