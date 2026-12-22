import type { ReactNode } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { Timestamp } from '../../lib/Timestamp'
import { useHasPassed } from '../../lib/useTimestamp'
import type {
  PluginPoolDetailInstanceResponse,
  PluginPoolDetailsResponse,
  PluginPoolInstanceState,
  PluginPoolReplicaResponse,
  PluginPoolReplicaState,
} from '../../contracts/generated/plugins'

type ChipColor = 'success' | 'warning' | 'error' | 'info' | 'default'

const REPLICA_STATES: Record<PluginPoolReplicaState, { label: string; color: ChipColor }> = {
  Active: { label: 'Active', color: 'success' },
  NotResponding: { label: 'Not responding', color: 'warning' },
  Joining: { label: 'Joining', color: 'info' },
  Stopping: { label: 'Stopping', color: 'default' },
  Dead: { label: 'Gone', color: 'error' },
}

const INSTANCE_COLORS: Record<PluginPoolInstanceState, ChipColor> = {
  Starting: 'info',
  Running: 'success',
  Failed: 'error',
  Stopping: 'default',
  Stopped: 'default',
}

function typeNames(details: PluginPoolDetailsResponse): Map<string, string> {
  return new Map((details.pool.types ?? []).map((type) => [type.pluginTypeId, type.displayName ?? type.pluginTypeId]))
}

function StartFailures({ instance }: { instance: PluginPoolDetailInstanceResponse }) {
  const { failedStarts, nextStartAt, state } = instance
  const due = useHasPassed(nextStartAt)
  if (!failedStarts) return null
  const count = `${failedStarts} failed ${failedStarts === 1 ? 'start' : 'starts'}`
  if (!nextStartAt) {
    return state === 'Starting' ? <Typography variant="body2" color="textSecondary">Starting again after {count}.</Typography> : null
  }
  return (
    <Typography variant="body2" color="textSecondary">
      {count}. {due ? 'The next try is due.' : <>Next try <Timestamp value={nextStartAt} variant="absolute" />.</>}
    </Typography>
  )
}

function InstanceRow({ instance, typeName }: { instance: PluginPoolDetailInstanceResponse; typeName: string }) {
  return (
    <Box component="li" data-testid={`instance-${instance.instanceId}`} sx={{ overflowWrap: 'anywhere' }}>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{instance.name}</Typography>
        <Typography variant="caption" color="textSecondary">{typeName}</Typography>
        {instance.state && <Chip size="small" variant="outlined" color={INSTANCE_COLORS[instance.state]} label={instance.state} />}
        {!instance.enabled && <Chip size="small" variant="outlined" label="Disabled" />}
        {instance.healthStatus && (
          <Typography variant="body2" color="textSecondary">Health: {instance.healthStatus}</Typography>
        )}
      </Stack>
      {instance.healthMessage && (
        <Typography variant="body2" color="textSecondary">{instance.healthMessage}</Typography>
      )}
      {instance.faultCode && (
        <Typography variant="body2" color="errorText">
          {instance.faultMessage ? `${instance.faultMessage} (${instance.faultCode})` : instance.faultCode}
        </Typography>
      )}
      <StartFailures instance={instance} />
    </Box>
  )
}

function InstanceList({ instances, names }: { instances: PluginPoolDetailInstanceResponse[]; names: Map<string, string> }) {
  return (
    <Stack component="ul" spacing={1} sx={{ listStyle: 'none', m: 0, mt: 1, p: 0 }}>
      {instances.map((instance) => (
        <InstanceRow key={instance.instanceId} instance={instance} typeName={names.get(instance.pluginTypeId) ?? instance.pluginTypeId} />
      ))}
    </Stack>
  )
}

function ReplicaRow({
  replica,
  instances,
  names,
  placementReadable,
}: {
  replica: PluginPoolReplicaResponse
  instances: PluginPoolDetailInstanceResponse[]
  names: Map<string, string>
  placementReadable: boolean
}) {
  const state = REPLICA_STATES[replica.state]
  const silent = replica.state === 'NotResponding' || replica.state === 'Dead'
  return (
    <Paper variant="outlined" sx={{ p: 2 }} data-testid={`replica-${replica.key}`}>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
        <Typography variant="subtitle2" sx={{ overflowWrap: 'anywhere' }}>{replica.hostName}</Typography>
        <Chip size="small" color={state.color} label={state.label} />
      </Stack>
      <Typography variant="body2" color="textSecondary">
        Started <Timestamp value={replica.startedAt} />
        {silent && <>. Last seen <Timestamp value={replica.lastSeenAt} /></>}
      </Typography>
      {instances.length > 0 ? (
        <InstanceList instances={instances} names={names} />
      ) : placementReadable ? (
        <Typography variant="body2" color="textSecondary" sx={{ mt: 1 }}>No plugin runs on this replica.</Typography>
      ) : null}
    </Paper>
  )
}

function Group({ title, note, children }: { title: string; note?: string; children: ReactNode }) {
  return (
    <Paper variant="outlined" sx={{ p: 2 }}>
      <Typography variant="subtitle2">{title}</Typography>
      {note && <Typography variant="body2" color="textSecondary">{note}</Typography>}
      {children}
    </Paper>
  )
}

export function PoolReplicaList({ details }: { details: PluginPoolDetailsResponse }) {
  const { replicas, instances, placementReadable, statesReadable } = details
  const names = typeNames(details)
  const unplaced = instances.filter((instance) => !placementReadable || instance.replicaKey === null)
  const idleTypes = (details.pool.types ?? []).filter((type) => type.instances.length === 0)

  return (
    <Stack spacing={2} sx={{ mt: 3 }}>
      <Typography variant="h6" component="h2">Replicas</Typography>
      {replicas === null && <Alert severity="warning">The replicas of this pool could not be read.</Alert>}
      {!placementReadable && <Alert severity="warning">Which replica runs each plugin could not be read.</Alert>}
      {!statesReadable && <Alert severity="warning">The state of the plugins could not be read.</Alert>}
      {replicas?.length === 0 && (
        <Typography variant="body2" color="textSecondary">No replica of this pool is listed.</Typography>
      )}
      {replicas?.map((replica) => (
        <ReplicaRow
          key={replica.key}
          replica={replica}
          instances={placementReadable ? instances.filter((instance) => instance.replicaKey === replica.key) : []}
          names={names}
          placementReadable={placementReadable}
        />
      ))}
      {unplaced.length > 0 && (
        <Group title={placementReadable ? 'Not placed on a replica' : 'Plugins of this pool'}>
          <InstanceList instances={unplaced} names={names} />
        </Group>
      )}
      {idleTypes.length > 0 && (
        <Group title="Types without an instance">
          {idleTypes.map((type) => (
            <Typography key={type.pluginTypeId} variant="body2">{type.displayName ?? type.pluginTypeId}</Typography>
          ))}
        </Group>
      )}
    </Stack>
  )
}
