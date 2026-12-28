import { Link as RouterLink } from 'react-router-dom'
import { Box, Chip, Link, Stack, Typography } from '@mui/material'
import type { z } from 'zod'
import {
  systemGatewayDetailSchema,
  systemPluginsDetailSchema,
  systemWorkloadsDetailSchema,
} from '../../contracts/generated/ops'
import { workloadVolumeStatusSchema } from '../../contracts/generated/workloads'
import type { Alert } from '../../contracts/alertContracts'
import { alertsOfFault, alertsOfSecretWait, alertsOfVolumesAwaitingDecision, firstComeMarks } from './alertClaims'
import { NativeAlertMarks } from './NativeAlertMarks'
import { supervisorStateLabel } from './supervisorStates'
import { usePluginInstances } from './usePluginNames'
import { useCanManageIntegrations } from '../auth/authStore'
import { Timestamp } from '../../lib/Timestamp'

type PluginsDetail = z.infer<typeof systemPluginsDetailSchema>
type WorkloadsDetail = z.infer<typeof systemWorkloadsDetailSchema>
type GatewayDetail = z.infer<typeof systemGatewayDetailSchema>
type VolumeStatus = z.infer<typeof workloadVolumeStatusSchema>

const PLUGINS_PATH = '/app/admin/plugins'
const LIST_SX = { listStyle: 'none', m: 0, p: 0 } as const
const ITEM_SX = { alignItems: 'baseline', flexWrap: 'wrap', columnGap: 1, rowGap: 0.25 } as const

export function PluginsBody({ detail, alerts = [] }: { detail: PluginsDetail; alerts?: readonly Alert[] }) {
  const { nameOf } = usePluginInstances()
  const canManage = useCanManageIntegrations()
  const diagnosticsLink = (instanceId: string) => (canManage ? `/app/admin/plugins/${instanceId}/diagnostics` : PLUGINS_PATH)
  const fresh = firstComeMarks()
  return (
    <Stack spacing={1.5}>
      {detail.faults.length > 0 ? (
        <Stack component="ul" spacing={0.75} sx={LIST_SX} aria-label="Faulted plugin instances">
          {detail.faults.map((fault) => (
            <Stack key={`${fault.replicaId}-${fault.instanceId}`} component="li" direction="row" sx={ITEM_SX}>
              <Link component={RouterLink} variant="body2" to={diagnosticsLink(fault.instanceId)} sx={{ fontWeight: 600 }}>{nameOf(fault.instanceId)}</Link>
              <Chip size="small" color="error" variant="outlined" label="Faulted" />
              <SupervisorStateChip state={fault.supervisorState} />
              <Typography variant="body2" color="textSecondary">on {fault.replicaId}</Typography>
              <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{fault.message}</Typography>
              <NativeAlertMarks alerts={fresh(alertsOfFault(alerts, fault.instanceId))} boxId="plugins" />
            </Stack>
          ))}
        </Stack>
      ) : null}
      {(detail.unhealthy ?? []).length > 0 ? (
        <Stack component="ul" spacing={0.75} sx={LIST_SX} aria-label="Unhealthy plugin instances">
          {(detail.unhealthy ?? []).map((issue) => (
            <Stack key={issue.instanceId} component="li" direction="row" sx={ITEM_SX}>
              <Link component={RouterLink} variant="body2" to={unhealthyLink(issue, diagnosticsLink)} sx={{ fontWeight: 600 }}>{nameOf(issue.instanceId)}</Link>
              <Chip size="small" color={issue.healthStatus === 'Degraded' || issue.healthStatus === 'NotConfigured' ? 'warning' : 'error'} variant="outlined" label={issue.healthStatus} />
              <SupervisorStateChip state={issue.supervisorState} />
              {issue.message ? <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{issue.message}</Typography> : null}
            </Stack>
          ))}
        </Stack>
      ) : null}
      {detail.waitingForSecrets.length > 0 ? (
        <Stack component="ul" spacing={0.75} sx={LIST_SX} aria-label="Plugin instances waiting for a secret">
          {detail.waitingForSecrets.map((wait) => (
            <Stack key={`${wait.replicaId}-${wait.instanceId}`} component="li" direction="row" sx={ITEM_SX}>
              <Link component={RouterLink} variant="body2" to={diagnosticsLink(wait.instanceId)} sx={{ fontWeight: 600 }}>{nameOf(wait.instanceId)}</Link>
              <Chip size="small" color="warning" variant="outlined" label="Waiting for a secret" />
              <Typography variant="body2" color="textSecondary">on {wait.replicaId}</Typography>
              <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{wait.reason}</Typography>
              <NativeAlertMarks alerts={fresh(alertsOfSecretWait(alerts, wait.instanceId))} boxId="plugins" />
            </Stack>
          ))}
        </Stack>
      ) : null}
    </Stack>
  )
}

function SupervisorStateChip({ state }: { state?: string | null }) {
  return state ? <Chip size="small" variant="outlined" label={supervisorStateLabel(state)} data-testid="supervisor-state" /> : null
}

function unhealthyLink(issue: { cause: string; instanceId: string }, diagnosticsLink: (instanceId: string) => string): string {
  if (issue.cause === 'Pool') return '/app/admin/plugin-pools'
  return issue.cause === 'Workload' || issue.cause === 'Session'
    ? `/app/admin/plugins/${issue.instanceId}/deployment`
    : diagnosticsLink(issue.instanceId)
}

function VolumeRow({ volume }: { volume: VolumeStatus }) {
  const resizing = volume.resizeState !== 'stable' && volume.resizeState !== 'unknown' && volume.resizeState !== 'missing'
  return (
    <Stack component="li" direction="row" sx={ITEM_SX}>
      <Typography variant="body2" sx={{ overflowWrap: 'anywhere' }}>{volume.mountPath}</Typography>
      <Typography variant="body2" color="textSecondary">
        {volume.actualCapacity ?? 'capacity not reported'}
        {volume.requestedSize && volume.requestedSize !== volume.actualCapacity ? ` (requested ${volume.requestedSize})` : ''}
      </Typography>
      {volume.storageClassName ? <Typography variant="caption" color="textSecondary">{volume.storageClassName}</Typography> : null}
      {resizing ? <Chip size="small" color="warning" variant="outlined" label={volume.resizeMessage ?? 'Resizing'} /> : null}
      {volume.resizeState === 'missing' ? <Chip size="small" color="error" variant="outlined" label="Claim missing" /> : null}
    </Stack>
  )
}

export function WorkloadsBody({ detail, canDecide, alerts = [] }: { detail: WorkloadsDetail; canDecide: boolean; alerts?: readonly Alert[] }) {
  const perPlugin = new Map<string, number>()
  for (const workload of detail.workloads) perPlugin.set(workload.pluginInstanceId, (perPlugin.get(workload.pluginInstanceId) ?? 0) + 1)
  return (
    <Stack spacing={1.5}>
      {detail.volumesAwaitingDecision > 0 ? (
        <Typography variant="body2" component="div" data-testid="volumes-awaiting-decision">
          {detail.volumesAwaitingDecision === 1 ? '1 detached volume awaits' : `${detail.volumesAwaitingDecision} detached volumes await`} a decision.{' '}
          <Link component={RouterLink} to="/app/admin/integrations/workload-orchestrator">{canDecide ? 'Decide' : 'Open retained data'}</Link>
          <NativeAlertMarks alerts={alertsOfVolumesAwaitingDecision(alerts)} boxId="workloads" />
        </Typography>
      ) : null}
      <Stack component="ul" spacing={1.25} sx={LIST_SX} aria-label="Workloads">
        {detail.workloads.map((workload) => {
          const volumes = detail.volumes.find((item) => item.workloadInstanceId === workload.id)
          const name = (perPlugin.get(workload.pluginInstanceId) ?? 0) > 1 ? `${workload.displayName} (${workload.workloadId})` : workload.displayName
          return (
            <Box component="li" key={workload.id}>
              <Stack direction="row" sx={ITEM_SX}>
                <Link component={RouterLink} variant="body2" to={`/app/admin/plugins/${workload.pluginInstanceId}/deployment`} sx={{ fontWeight: 600 }}>{name}</Link>
                <Chip size="small" color={workload.needsAttention ? 'warning' : 'default'} variant="outlined" label={workload.state} />
              </Stack>
              {workload.needsAttention && workload.stateMessage ? (
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', overflowWrap: 'anywhere' }} data-testid="workload-state-message">
                  {workload.stateMessage}
                </Typography>
              ) : null}
              {volumes ? (
                volumes.providerAvailable && volumes.volumes.length > 0 ? (
                  <Stack component="ul" spacing={0.25} sx={{ ...LIST_SX, pl: 2, mt: 0.5 }} aria-label={`Volumes of ${name}`}>
                    {volumes.volumes.map((volume) => <VolumeRow key={volume.volumeId} volume={volume} />)}
                  </Stack>
                ) : (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', pl: 2 }}>
                    {volumes.message ?? (volumes.providerAvailable ? 'No volumes.' : 'The provider does not report volume capacity.')}
                  </Typography>
                )
              ) : null}
            </Box>
          )
        })}
      </Stack>
    </Stack>
  )
}

export function GatewayBody({ detail }: { detail: GatewayDetail }) {
  const perPlugin = new Map<string, number>()
  for (const item of detail.workloads) perPlugin.set(item.pluginInstanceId, (perPlugin.get(item.pluginInstanceId) ?? 0) + 1)
  const nameOf = (workloadInstanceId: string) => {
    const item = detail.workloads.find((candidate) => candidate.workloadInstanceId === workloadInstanceId)
    if (!item) return `Workload ${workloadInstanceId.slice(0, 8)}`
    return (perPlugin.get(item.pluginInstanceId) ?? 0) > 1 ? `${item.displayName} (${item.workloadId})` : item.displayName
  }
  const live = new Set(detail.liveSessions.map((session) => session.instanceId))
  return (
    <Stack spacing={1.5}>
      {detail.totalInstancesWithDiagnostics > 0 ? (
        <Typography variant="body2" data-testid="gateway-connected">
          {detail.lastSeenConnectedFromDiagnostics} of {detail.totalInstancesWithDiagnostics} workloads with diagnostics have a live session.
        </Typography>
      ) : null}
      {detail.recentHandshakeFailures.length > 0 ? (
        <Stack component="ul" spacing={0.75} sx={LIST_SX} aria-label="Recent handshake failures">
          {detail.recentHandshakeFailures.map((failure) => (
            <Stack key={failure.instanceId} component="li" direction="row" sx={ITEM_SX}>
              <Typography variant="body2" sx={{ fontWeight: 600 }}>{nameOf(failure.instanceId)}</Typography>
              {live.has(failure.instanceId) ? null : <Chip size="small" color="warning" variant="outlined" label="No live session" />}
              <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
                {failure.lastAttemptState}{failure.lastAttemptDetail ? `: ${failure.lastAttemptDetail}` : ''}
              </Typography>
              {failure.lastAttemptAtUtc ? <Typography variant="caption" color="textSecondary"><Timestamp value={failure.lastAttemptAtUtc} /></Typography> : null}
            </Stack>
          ))}
        </Stack>
      ) : null}
      {detail.liveSessions.length > 0 ? (
        <Stack component="ul" spacing={0.5} sx={LIST_SX} aria-label="Live sessions">
          {detail.liveSessions.map((session) => (
            <Stack key={session.sessionId} component="li" direction="row" sx={ITEM_SX}>
              <Typography variant="body2">{nameOf(session.instanceId)}</Typography>
              <Typography variant="caption" color="textSecondary">version {session.appVersion} · connected <Timestamp value={session.connectedAtUtc} fallback="Not reported" /></Typography>
            </Stack>
          ))}
        </Stack>
      ) : null}
    </Stack>
  )
}
