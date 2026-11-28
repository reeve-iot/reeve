import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import type {
  WorkloadGatewaySession,
  WorkloadGatewayStatusResponse,
  WorkloadHandshakeFailure,
} from '../../../contracts/generated/workloads'
import { Timestamp } from '../../../lib/Timestamp'

export function GatewayStatusPanel() {
  const statusQuery = useQuery({
    queryKey: workloadQueryKeys.gatewayStatus,
    queryFn: ({ signal }) => apiClient.workloads.orchestratorSettings.gatewayStatus(signal),
  })

  const data = statusQuery.data

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="gateway-status-panel">
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Gateway status
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Live sessions &amp; recent handshake failures
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Live gateway sessions are the authoritative presence registry (real connections). Recent handshake
          failures and the last-seen-connected count come from the durable diagnostics read-model — a
          last-known state, not a live count.
        </Typography>

        {statusQuery.isLoading && (
          <Typography variant="body2" color="textSecondary">
            Loading gateway status…
          </Typography>
        )}

        {statusQuery.isError && (
          <Alert severity="error" role="alert">
            {(statusQuery.error as Error).message}
          </Alert>
        )}

        {data && <GatewayStatusBody data={data} />}
      </CardContent>
    </Card>
  )
}

function GatewayStatusBody({ data }: { data: WorkloadGatewayStatusResponse }) {
  const noLive = data.liveSessions.length === 0
  const noFailures = data.recentHandshakeFailures.length === 0

  return (
    <Stack spacing={2}>
      <Box>
        <Stack direction="row" spacing={1} sx={{ mb: 1, alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
          <Chip
            size="small"
            color={data.liveSessionCount > 0 ? 'success' : 'default'}
            label={`${data.liveSessionCount} live session${data.liveSessionCount === 1 ? '' : 's'}`}
            data-testid="gateway-live-session-count"
          />
          <Typography variant="caption" color="textSecondary">
            Authoritative — from the presence registry
          </Typography>
        </Stack>

        {noLive ? (
          <Typography variant="body2" color="textSecondary" data-testid="gateway-no-live-sessions">
            No live gateway sessions.
          </Typography>
        ) : (
          <Stack spacing={0.75} divider={<Divider flexItem />}>
            {data.liveSessions.map((s) => (
              <LiveSessionRow key={s.sessionId} session={s} />
            ))}
          </Stack>
        )}
      </Box>

      <Divider />

      <Box>
        <Typography variant="subtitle2" sx={{ fontWeight: 700, mb: 0.5 }}>
          Recent handshake failures
        </Typography>
        {noFailures ? (
          <Typography variant="body2" color="textSecondary" data-testid="gateway-no-failures">
            No recent handshake failures.
          </Typography>
        ) : (
          <Stack spacing={0.75} divider={<Divider flexItem />}>
            {data.recentHandshakeFailures.map((f) => (
              <HandshakeFailureRow key={f.instanceId} failure={f} />
            ))}
          </Stack>
        )}
      </Box>

      <Typography variant="caption" color="textSecondary" data-testid="gateway-last-seen-diagnostics">
        From diagnostics (last-known, not live): {data.lastSeenConnectedFromDiagnostics} of{' '}
        {data.totalInstancesWithDiagnostics} instance(s) with recorded diagnostics last reached a live session.
      </Typography>
    </Stack>
  )
}

function shortId(id: string): string {
  return id.slice(0, 8)
}

function LiveSessionRow({ session }: { session: WorkloadGatewaySession }) {
  return (
    <Box sx={{ py: 0.5 }} data-testid="gateway-live-session-row">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 0.5 }}>
        <Typography variant="body2" sx={{ fontFamily: 'monospace', fontWeight: 600 }}>
          {shortId(session.instanceId)}
        </Typography>
        <Chip size="small" variant="outlined" label={`v${session.appVersion}`} />
      </Stack>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        connected <Timestamp value={session.connectedAtUtc} /> · last activity <Timestamp value={session.lastActivityUtc} />
      </Typography>
    </Box>
  )
}

function HandshakeFailureRow({ failure }: { failure: WorkloadHandshakeFailure }) {
  return (
    <Box sx={{ py: 0.5 }} data-testid="gateway-failure-row">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 0.5 }}>
        <Typography variant="body2" sx={{ fontFamily: 'monospace', fontWeight: 600 }}>
          {shortId(failure.instanceId)}
        </Typography>
        <Chip size="small" color="error" variant="outlined" label={failure.lastAttemptState} />
      </Stack>
      {failure.lastAttemptDetail ? (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
          {failure.lastAttemptDetail}
        </Typography>
      ) : null}
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        {failure.lastAttemptAtUtc ? <>attempted <Timestamp value={failure.lastAttemptAtUtc} /></> : 'no attempt timestamp'}
        {' · '}
        disconnect: {failure.lastDisconnectCause}
        {failure.lastDisconnectAtUtc ? <> (<Timestamp value={failure.lastDisconnectAtUtc} />)</> : ''}
      </Typography>
    </Box>
  )
}
