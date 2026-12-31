import { useEffect, useState } from 'react'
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
import type { WorkloadLogLine, WorkloadLogsResponse } from '../../../contracts/generated/workloads'
import { LOG_FLUSH_DELAY_MS, appendBounded, queueBounded } from './logBuffer'

const LOG_TAIL_LINES = 200
function useWorkloadLogStream(id: string, replica: string | undefined, previous: boolean, available: boolean) {
  const [follow, setFollow] = useState(false)
  const [stopped, setStopped] = useState(false)
  const [lines, setLines] = useState<WorkloadLogLine[]>([])
  const view = JSON.stringify([id, replica ?? null, previous])
  const [shownView, setShownView] = useState(view)

  if (shownView !== view) {
    setShownView(view)
    setLines([])
    setStopped(false)
  }

  const enabled = follow && available && !previous

  useEffect(() => {
    if (!enabled) return undefined

    let disposed = false
    let replaceShown = true
    let pending: WorkloadLogLine[] = []
    let flushTimer: ReturnType<typeof setTimeout> | null = null

    const flush = () => {
      if (flushTimer !== null) clearTimeout(flushTimer)
      flushTimer = null
      if (disposed || pending.length === 0) return
      const batch = pending
      const replace = replaceShown
      pending = []
      replaceShown = false
      setLines((prev) => appendBounded(replace ? [] : prev, batch))
    }

    const end = () => {
      if (disposed) return
      flush()
      setFollow(false)
      setStopped(true)
    }

    const connection: HubConnection = hubConnectionBuilder('/hubs/workload-logs')
      .withAutomaticReconnect([0, 1000, 2000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()

    const open = () => {
      if (disposed) return
      if (flushTimer !== null) clearTimeout(flushTimer)
      flushTimer = null
      pending = []
      replaceShown = true
      const source = replica
        ? connection.stream<WorkloadLogLine>('StreamReplicaLogs', id, replica, LOG_TAIL_LINES)
        : connection.stream<WorkloadLogLine>('StreamLogs', id, LOG_TAIL_LINES)
      source.subscribe({
        next: (line: WorkloadLogLine) => {
          if (disposed) return
          queueBounded(pending, line)
          flushTimer ??= setTimeout(flush, LOG_FLUSH_DELAY_MS)
        },
        error: () => {
          queueMicrotask(() => {
            if (connection.state === HubConnectionState.Connected) end()
          })
        },
        complete: end,
      })
    }

    connection.onreconnected(open)
    connection.onclose(end)
    void connection.start().then(open).catch(end)

    return () => {
      disposed = true
      if (flushTimer !== null) clearTimeout(flushTimer)
      if (connection.state !== HubConnectionState.Disconnected) {
        void connection.stop()
      }
    }
  }, [id, replica, enabled])

  const toggleFollow = (next: boolean) => {
    setFollow(next)
    setStopped(false)
    if (!next) setLines([])
  }

  return { follow, stopped, lines: !previous && (follow || stopped) ? lines : [], toggleFollow }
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
  const tailLines = LOG_TAIL_LINES

  const logsQuery = useQuery({
    queryKey: [...workloadQueryKeys.logs(id), previous ? 'previous' : 'current', replica ?? null],
    queryFn: ({ signal }) => apiClient.workloads.logs(id, { previous, tailLines, replica }, signal),
  })

  const data = logsQuery.data

  const stream = useWorkloadLogStream(id, replica, previous, Boolean(data?.providerAvailable))
  const displayLines: WorkloadLogLine[] = stream.lines.length > 0 ? stream.lines : (data?.lines ?? [])

  return (
    <Box data-testid={`workload-logs-panel-${id}`}>
      {note && data?.providerAvailable ? (
        <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
          {note}
        </Typography>
      ) : null}
      <LogControls
        hideHeading={hideHeading}
        previous={previous}
        onPreviousChange={setPrevious}
        follow={stream.follow}
        followDisabled={previous || !data?.providerAvailable}
        onFollowChange={stream.toggleFollow}
      />

      {stream.stopped ? (
        <Typography variant="body2" color="textSecondary" role="status" sx={{ mb: 1 }}>
          The live log stopped. Turn on Follow live to start it again.
        </Typography>
      ) : null}

      {previous && data?.providerAvailable && data.lines.length > 0 && !data.lines.some((line) => line.isRestartMarker) ? (
        <Typography variant="body2" color="textSecondary" role="status" sx={{ mb: 1 }}>
          There is no log of a previous container. This is the log of the current one.
        </Typography>
      ) : null}

      <LogBody
        loading={logsQuery.isLoading}
        data={data}
        lines={displayLines}
        provider={provider}
        hideSessionDiagnosticsHint={hideSessionDiagnosticsHint}
      />

      {data?.truncated ? (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          Older lines were dropped to fit the requested tail ({tailLines} lines).
        </Typography>
      ) : null}
    </Box>
  )
}

function LogControls({
  hideHeading,
  previous,
  onPreviousChange,
  follow,
  followDisabled,
  onFollowChange,
}: {
  hideHeading: boolean
  previous: boolean
  onPreviousChange: (next: boolean) => void
  follow: boolean
  followDisabled: boolean
  onFollowChange: (next: boolean) => void
}) {
  return (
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
            onChange={(event) => onPreviousChange(event.target.checked)}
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
            disabled={followDisabled}
            onChange={(event) => onFollowChange(event.target.checked)}
            slotProps={{ input: { 'aria-label': 'Follow live' } }}
          />
        }
        label="Follow live"
      />
    </Stack>
  )
}

function logLineText(line: WorkloadLogLine): string {
  if (line.isGapMarker) return '─── Some lines were skipped ───'
  if (line.isRestartMarker) return '─── container restarted ───'
  return line.text
}

function LogBody({
  loading,
  data,
  lines,
  provider,
  hideSessionDiagnosticsHint,
}: {
  loading: boolean
  data: WorkloadLogsResponse | undefined
  lines: WorkloadLogLine[]
  provider: WorkloadProvider | null
  hideSessionDiagnosticsHint: boolean
}) {
  if (loading) return <CircularProgress size={16} />
  if (data && !data.providerAvailable) {
    return (
      <ManualModeChecklist message={data.message} provider={provider} hideSessionDiagnosticsHint={hideSessionDiagnosticsHint} />
    )
  }
  if (lines.length === 0) {
    return (
      <Typography variant="body2" color="textSecondary">
        {data?.message ?? 'No log output yet.'}
      </Typography>
    )
  }
  return (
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
      {lines.map((line, index) => (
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
          {logLineText(line)}
        </Box>
      ))}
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
