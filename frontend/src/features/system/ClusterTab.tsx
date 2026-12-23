import { useId, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import {
  Alert, AlertTitle, Box, Button, Chip, Collapse, Dialog, DialogActions, DialogContent, DialogContentText, DialogTitle, Paper, Skeleton, Stack, Typography,
} from '@mui/material'
import type { Alert as AlertDto } from '../../contracts/alertContracts'
import { systemReplicasDetailSchema, type SystemReplica } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { formatTimestamp } from '../../lib/formatDate'
import { queryKeys } from '../../lib/queryKeys'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useAuthStore, useIsCapabilityOn } from '../auth/authStore'
import { AlertRows, AlertsLink } from './AlertRows'
import { BackgroundWorkBox } from './BackgroundWorkBox'
import { ClusterLogs } from './ClusterLogs'
import { detailOf } from './detailOf'
import { LoadFailure } from './LoadFailure'
import { replicaErrorMessage } from './replicaErrors'
import { useAreaAlerts } from './useBoxAlerts'
import { useSystemStatus } from './useSystemStatus'

const EMPTY_PERMISSIONS: readonly string[] = []
const REFRESH_MS = 10_000

interface ReplicaCardProps {
  replica: SystemReplica
  alone: boolean
  busy: boolean
  restartAllowed: boolean
  onRestart: () => void
}

function ReplicaCard({ replica, alone, busy, restartAllowed, onRestart }: ReplicaCardProps) {
  const [logsOpen, setLogsOpen] = useState(false)
  const logsId = useId()
  return (
    <Paper component="li" variant="outlined" data-testid={`replica-${replica.replicaId}`} sx={{ p: { xs: 1.5, sm: 2 } }}>
      <Stack sx={{ gap: 1 }}>
        <Stack direction="row" sx={{ alignItems: 'center', flexWrap: 'wrap', columnGap: 1.25, rowGap: 0.5 }}>
          <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{replica.replicaId}</Typography>
          {replica.isCurrent && !alone ? <Chip size="small" variant="outlined" label="this one" /> : null}
          {replica.answered ? null : <Chip size="small" color="warning" label="Did not answer" />}
        </Stack>
        <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
          build {replica.build} · {replica.address} · started {formatTimestamp(replica.startedAtUtc, { variant: 'absolute' })}
        </Typography>
        <Stack direction="row" sx={{ gap: 1, flexWrap: 'wrap' }}>
          <Button size="small" variant="outlined" aria-expanded={logsOpen} aria-controls={logsId} onClick={() => setLogsOpen(!logsOpen)}>Logs</Button>
          <Button
            size="small"
            variant="outlined"
            color="warning"
            disabled={busy || !restartAllowed}
            title={restartAllowed ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={onRestart}
          >
            Restart
          </Button>
        </Stack>
      </Stack>
      <Box id={logsId}>
        <Collapse in={logsOpen} unmountOnExit>
          <Box sx={{ pt: 1.5 }}><ClusterLogs replicaId={replica.replicaId} /></Box>
        </Collapse>
      </Box>
    </Paper>
  )
}

function RestartDialog({ open, replicaId, onCancel, onConfirm }: { open: boolean; replicaId: string; onCancel: () => void; onConfirm: () => void }) {
  return (
    <Dialog open={open} onClose={onCancel} fullWidth maxWidth="xs">
      <DialogTitle>Restart replica?</DialogTitle>
      <DialogContent>
        <DialogContentText data-testid="cluster-confirm-text">
          This shuts down replica <strong style={{ overflowWrap: 'anywhere' }}>{replicaId}</strong> immediately. The orchestrator relaunches it under its
          restart policy.
        </DialogContentText>
      </DialogContent>
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button variant="contained" color="warning" onClick={onConfirm} data-testid="cluster-confirm-button">Restart</Button>
      </DialogActions>
    </Dialog>
  )
}

function Replicas({ replicas }: { replicas: readonly SystemReplica[] }) {
  const queryClient = useQueryClient()
  const [target, setTarget] = useState('')
  const [confirming, setConfirming] = useState(false)
  const hostOperationsOn = useIsCapabilityOn('hostOperations')
  const refresh = () => { void queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }) }
  const restart = useMutation({
    mutationFn: (replicaId: string) => apiClient.system.restartReplica(replicaId),
    onSuccess: refresh,
    onError: refresh,
  })
  const differentBuilds = new Set(replicas.map((replica) => replica.build)).size > 1

  return (
    <Stack spacing={1.5}>
      {hostOperationsOn ? null : <CapabilitySwitchedOffNotice />}
      {differentBuilds ? <Alert severity="info">Replicas run different builds; an upgrade is under way.</Alert> : null}
      {restart.data ? (
        <Alert severity="info" data-testid="restart-acknowledged">
          <AlertTitle>Restart requested</AlertTitle>
          Replica <strong>{restart.data.replicaId}</strong> confirmed the request and is shutting down. Its orchestrator relaunches it.
        </Alert>
      ) : null}
      {restart.error ? (
        <Alert severity="error" data-testid="cluster-action-error">
          <AlertTitle>Replica {restart.variables}</AlertTitle>
          {replicaErrorMessage(restart.error)}
        </Alert>
      ) : null}
      {replicas.length === 0 ? <Typography color="textSecondary">No replicas are known yet.</Typography> : (
        <Stack component="ul" aria-label="Replicas" sx={{ listStyle: 'none', m: 0, p: 0, gap: 1.5 }}>
          {replicas.map((replica) => (
            <ReplicaCard
              key={replica.replicaId}
              replica={replica}
              alone={replicas.length === 1}
              busy={restart.isPending}
              restartAllowed={hostOperationsOn}
              onRestart={() => { setTarget(replica.replicaId); setConfirming(true) }}
            />
          ))}
        </Stack>
      )}
      <RestartDialog
        open={confirming}
        replicaId={target}
        onCancel={() => setConfirming(false)}
        onConfirm={() => { setConfirming(false); restart.mutate(target) }}
      />
    </Stack>
  )
}

function ClusterAlerts({ alerts, failure, onRetry }: { alerts: readonly AlertDto[]; failure: Error | null; onRetry: () => void }) {
  if (failure) return <LoadFailure what="The alerts" error={failure} onRetry={onRetry} />
  if (alerts.length === 0) return null
  return (
    <Paper variant="outlined" component="section" aria-labelledby="cluster-alerts-heading" sx={{ p: { xs: 1.5, sm: 2 } }}>
      <Typography id="cluster-alerts-heading" variant="subtitle1" component="h3" sx={{ fontWeight: 700, pb: 1 }}>Alerts</Typography>
      <Stack spacing={1}>
        <AlertRows alerts={alerts} />
        <AlertsLink boxId="cluster" />
      </Stack>
    </Paper>
  )
}

function Loading() {
  return (
    <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="cluster-loading">
      {[0, 1, 2].map((row) => <Skeleton key={row} variant="text" height={36} />)}
    </Paper>
  )
}

export function ClusterTab() {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const status = useSystemStatus(REFRESH_MS)
  const alerts = useAreaAlerts('Cluster', permissions.includes('home.manage'))
  const box = status.data?.boxes.find((candidate) => candidate.id === 'cluster')
  const detail = box ? detailOf(box, systemReplicasDetailSchema) : null

  if (!permissions.includes('home.manage')) {
    return <Alert severity="info" data-testid="cluster-denied">Cluster details need the permission to manage the home.</Alert>
  }
  if (!status.data && !status.error) return <Loading />
  if (status.data && !box) return <Alert severity="info" data-testid="cluster-denied">Your account cannot see the cluster.</Alert>
  return (
    <Stack spacing={2.5}>
      <ClusterAlerts alerts={alerts.data?.items ?? []} failure={alerts.error} onRetry={() => void alerts.refetch()} />
      {detail ? <Replicas replicas={detail.replicas} /> : (
        <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void status.refetch()}>Retry</Button>}>
          {box ? box.fact : `The cluster state could not be loaded: ${status.error?.message}`}
        </Alert>
      )}
      <BackgroundWorkBox />
    </Stack>
  )
}
