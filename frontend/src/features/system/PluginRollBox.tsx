import { useState, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Alert as MuiAlert, Box, Button, Chip, Divider, Skeleton, Stack, Typography } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import type { PluginRollResponse } from '../../contracts/generated/workloads'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { AlertRow } from '../alerts/AlertRow'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { rollIntentId } from './rollIntent'
import { Timestamp } from '../../lib/Timestamp'

const rollKey = (intentId: string) => ['system', 'plugin-roll', intentId] as const

function errorText(error: unknown, fallback: string) {
  return error instanceof Error ? error.message : fallback
}

function RollState({ roll }: { roll: PluginRollResponse }) {
  const reason = roll.haltedReason ?? roll.outcomeReason
  let chip: ReactNode
  if (roll.givenUp) chip = <Chip size="small" variant="outlined" label={<>Given up{roll.givenUpAtUtc ? <> <Timestamp value={roll.givenUpAtUtc} /></> : ''}</>} />
  else if (roll.halted) chip = <Chip size="small" color="error" variant="outlined" label={`Halted${roll.haltedReplicaId ? ` on ${roll.haltedReplicaId}` : ''}`} />
  else if (roll.outcome) chip = <Chip size="small" color={/fail/i.test(roll.outcome) ? 'error' : 'default'} variant="outlined" label={roll.outcome} />
  else chip = <Chip size="small" color="warning" variant="outlined" label="Waiting" />
  return (
    <Stack spacing={0.5}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 0.5 }}>
        {chip}
        <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
          {roll.pluginTypeId} to {roll.targetVersion}
        </Typography>
      </Stack>
      {reason ? <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>{reason}</Typography> : null}
      {roll.faults.length > 0 ? (
        <Stack component="ul" spacing={0.25} sx={{ listStyle: 'none', m: 0, p: 0 }} aria-label="Faults at the target version">
          {roll.faults.map((fault) => (
            <Typography key={fault.key} component="li" variant="caption" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
              {fault.replicaId}: {fault.reason}{fault.count > 1 ? ` (x${fault.count})` : ''}
            </Typography>
          ))}
        </Stack>
      ) : null}
    </Stack>
  )
}

function RollActions({ alert, intentId }: { alert: Alert; intentId: string }) {
  const queryClient = useQueryClient()
  const [confirming, setConfirming] = useState(false)
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const query = useQuery({ queryKey: rollKey(intentId), queryFn: ({ signal }) => apiClient.workloads.updates.roll(intentId, signal), retry: false })
  const settled = () => Promise.all([
    queryClient.invalidateQueries({ queryKey: rollKey(intentId) }),
    queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }),
    queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }),
  ])
  const retry = useMutation({
    mutationFn: (haltId: string) => apiClient.workloads.updates.retryRoll(intentId, haltId),
    onError: () => undefined,
    onSettled: settled,
  })
  const giveUp = useMutation({
    mutationFn: () => apiClient.workloads.updates.giveUpRoll(intentId),
    onError: () => undefined,
    onSettled: () => { setConfirming(false); return settled() },
  })
  if (query.isError) {
    return (
      <MuiAlert severity="error" action={<Button color="inherit" size="small" onClick={() => void query.refetch()}>Retry</Button>}>
        The plugin roll could not be read: {errorText(query.error, 'the request failed')}
      </MuiAlert>
    )
  }
  if (!query.data) return <Skeleton variant="text" width="50%" aria-label="Loading the plugin roll" />
  const roll = query.data
  const busy = retry.isPending || giveUp.isPending || !pluginInstallOn
  return (
    <Stack spacing={1} data-testid={`roll-${alert.id}`}>
      <RollState roll={roll} />
      {alert.canAct && !pluginInstallOn ? <CapabilitySwitchedOffNotice /> : null}
      {alert.canAct ? (
        <Stack direction="row" spacing={1}>
          <Button size="small" variant="contained" disabled={busy || !roll.halted || !roll.haltId || roll.givenUp} onClick={() => roll.haltId && retry.mutate(roll.haltId)}>
            Retry
          </Button>
          <Button size="small" variant="outlined" color="error" disabled={busy || roll.givenUp} onClick={() => setConfirming(true)}>
            Give up
          </Button>
        </Stack>
      ) : null}
      {retry.isError ? <MuiAlert severity="error">{errorText(retry.error, 'Retry failed.')}</MuiAlert> : null}
      {giveUp.isError ? <MuiAlert severity="error">{errorText(giveUp.error, 'Giving up failed.')}</MuiAlert> : null}
      {retry.isSuccess ? <MuiAlert severity="success">{retry.data.message}</MuiAlert> : null}
      <ConfirmDialog
        open={confirming}
        title="Give up this update?"
        message="The update ends as rollback-failed and nothing is undone. With the new version pinned, the replicas still on the previous version move to it within minutes."
        confirmLabel="Give up"
        busy={giveUp.isPending}
        onConfirm={() => giveUp.mutate()}
        onCancel={() => setConfirming(false)}
      />
    </Stack>
  )
}

export function RollRows({ alerts }: { alerts: readonly Alert[] }) {
  return (
    <Stack divider={<Divider flexItem />} spacing={1.5}>
      {alerts.map((alert) => {
        const intentId = alert.kind === 'plugin.roll_incomplete' ? rollIntentId(alert) : null
        return (
          <Box key={alert.id} data-testid={`roll-alert-${alert.id}`}>
            <Stack spacing={1}>
              <AlertRow alert={alert} />
              {intentId && alert.canAct ? <RollActions alert={alert} intentId={intentId} /> : null}
            </Stack>
          </Box>
        )
      })}
    </Stack>
  )
}
