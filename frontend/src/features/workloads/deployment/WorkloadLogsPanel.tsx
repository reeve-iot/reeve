import { useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { hubConnectionBuilder } from '../../../lib/hubConnection'
import { workloadQueryKeys } from '../queryKeys'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type { WorkloadLogLine } from '../../../contracts/generated/workloads'
import { LOG_FLUSH_DELAY_MS, appendBounded, queueBounded } from './logBuffer'

const LOG_TAIL_LINES = 200
function useWorkloadLogStream(id: string, replica: string | undefined, enabled: boolean): { lines: WorkloadLogLine[]; streaming: boolean } {
  const [lines, setLines] = useState<WorkloadLogLine[]>([])
  const [streaming, setStreaming] = useState(false)
  const pending = useRef<WorkloadLogLine[]>([])
  const [shownReplica, setShownReplica] = useState(replica)

  if (shownReplica !== replica) {
    setShownReplica(replica)
    setLines([])
    setStreaming(false)
  }

  useEffect(() => {
    if (!enabled) return undefined

    let disposed = false
    let flushTimer: ReturnType<typeof setTimeout> | null = null

    const flush = () => {
      flushTimer = null
      if (disposed) return
      const batch = pending.current
      pending.current = []
      setLines((prev) => appendBounded(prev, batch))
    }

    const connection: HubConnection = hubConnectionBuilder('/hubs/workload-logs')
      .withAutomaticReconnect([0, 1000, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()

    const start = async () => {
      try {
        await connection.start()
        if (disposed) return
        pending.current = []
        setLines([])
        setStreaming(true)
        const source = replica
          ? connection.stream<WorkloadLogLine>('StreamReplicaLogs', id, replica, LOG_TAIL_LINES)
          : connection.stream<WorkloadLogLine>('StreamLogs', id, LOG_TAIL_LINES)
        source.subscribe({
          next: (line: WorkloadLogLine) => {
            if (disposed) return
            queueBounded(pending.current, line)
            flushTimer ??= setTimeout(flush, LOG_FLUSH_DELAY_MS)
          },
          error: () => {
            if (!disposed) setStreaming(false)
          },
          complete: () => {
            if (!disposed) setStreaming(false)
          },
        })
      } catch {
        if (!disposed) setStreaming(false)
      }
    }

    void start()

    return () => {
      disposed = true
      if (flushTimer !== null) clearTimeout(flushTimer)
      pending.current = []
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop()
      }
    }
  }, [id, replica, enabled])

  return { lines: enabled ? lines : [], streaming: enabled ? streaming : false }
}

export function WorkloadLogsPanel({
  id,
  provider,
  replica,
  note,
  hideHeading = false,
  hideSessionDiagnosticsHint = false,
}: {
  id: string
  provider: WorkloadProvider | null
  replica?: string
  note?: string
  hideHeading?: boolean
  hideSessionDiagnosticsHint?: boolean
}) {
  const [previous, setPrevious] = useState(false)
  const [follow, setFollow] = useState(false)
  const tailLines = LOG_TAIL_LINES

  const logsQuery = useQuery({
    queryKey: [...workloadQueryKeys.logs(id), previous ? 'previous' : 'current', replica ?? null],
    queryFn: ({ signal }) => apiClient.workloads.logs(id, { previous, tailLines, replica }, signal),
  })

  const data = logsQuery.data

  const stream = useWorkloadLogStream(id, replica, follow && Boolean(data?.providerAvailable) && !previous)
  const displayLines: WorkloadLogLine[] =
    stream.streaming && stream.lines.length > 0 ? stream.lines : (data?.lines ?? [])

  return (
    <Box data-testid={`workload-logs-panel-${id}`}>
      {note && data?.providerAvailable ? (
        <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
          {note}
        </Typography>
      ) : null}
      <Stack direction="row" spacing={2} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', mb: 1 }}>
        {hideHeading ? null : (
          <Typography variant="subtitle2" color="textSecondary">
            Logs
          </Typography>
        )}
        <FormControlLabel
          control={
            <Switch
              size="small"
              checked={previous}
              onChange={(event) => setPrevious(event.target.checked)}
              slotProps={{ input: { 'aria-label': 'Previous container' } }}
            />
          }
          label="Previous container"
        />
        <FormControlLabel
          control={
            <Switch
              size="small"
              checked={follow}
              disabled={previous || !data?.providerAvailable}
              onChange={(event) => setFollow(event.target.checked)}
              slotProps={{ input: { 'aria-label': 'Follow live' } }}
            />
          }
          label="Follow live"
        />
      </Stack>

      {logsQuery.isLoading ? (
        <CircularProgress size={16} />
      ) : data && !data.providerAvailable ? (
        <ManualModeChecklist message={data.message} provider={provider} hideSessionDiagnosticsHint={hideSessionDiagnosticsHint} />
      ) : displayLines.length > 0 ? (
        <Box
          component="pre"
          data-testid="workload-logs-body"
          sx={{
            m: 0,
            p: 1,
            maxHeight: 320,
            overflow: 'auto',
            fontSize: '0.75rem',
            bgcolor: 'action.hover',
            borderRadius: 1,
            whiteSpace: 'pre-wrap',
            wordBreak: 'break-all',
          }}
        >
          {displayLines.map((line, index) => (
            <Box
              key={index}
              component="span"
              data-testid={line.isGapMarker ? 'workload-logs-gap-marker' : undefined}
              sx={{
                display: 'block',
                color: line.isRestartMarker || line.isGapMarker ? 'text.secondary' : undefined,
                fontStyle: line.isGapMarker ? 'italic' : undefined,
              }}
            >
              {line.isGapMarker
                ? '─── Some lines were skipped ───'
                : line.isRestartMarker
                  ? '─── container restarted ───'
                  : line.text}
            </Box>
          ))}
        </Box>
      ) : (
        <Typography variant="body2" color="textSecondary">
          {data?.message ?? 'No log output yet.'}
        </Typography>
      )}

      {data?.truncated ? (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          Older lines were dropped to fit the requested tail ({tailLines} lines).
        </Typography>
      ) : null}
    </Box>
  )
}

function ManualModeChecklist({
  message,
  provider,
  hideSessionDiagnosticsHint,
}: {
  message: string | null | undefined
  provider: WorkloadProvider | null
  hideSessionDiagnosticsHint: boolean
}) {
  const isManual = provider === 'manual'
  return (
    <Alert severity="info" data-testid="workload-logs-manual-checklist">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        {isManual ? 'Logs are not streamed in manual mode' : 'Logs are not available right now'}
      </Typography>
      {message ? (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
          {message}
        </Typography>
      ) : null}
      <Typography variant="body2" component="ul" sx={{ pl: 2, m: 0 }}>
        {isManual ? (
          <>
            <li>Reeve does not run this workload — inspect the logs on the system you deployed it to.</li>
            <li>Confirm the external gateway URL is set and reachable in the orchestrator settings (Integrations → Workloads).</li>
            {hideSessionDiagnosticsHint ? null : (
              <li>Check the manual-mode session diagnostics below for the last connect/disconnect cause.</li>
            )}
            <li>Re-render the deployment artifact if the token or spec changed, then re-apply it.</li>
          </>
        ) : (
          <>
            <li>No runtime provider is currently registered for this workload&apos;s provider.</li>
            <li>Verify the orchestrator provider is configured and reachable (Integrations → Workloads).</li>
            <li>Once a provider reports back, logs appear here automatically — no page reload needed.</li>
          </>
        )}
      </Typography>
    </Alert>
  )
}
