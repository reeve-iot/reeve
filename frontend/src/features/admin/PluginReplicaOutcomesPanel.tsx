import { useRef } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import Link from '@mui/material/Link'
import Alert from '@mui/material/Alert'
import Chip from '@mui/material/Chip'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { ApiError } from '../../lib/http'
import type {
  PluginReplicaBlockUninstallResponse,
  PluginReplicaBlockUpdateResponse,
  PluginReplicaOutcomeResponse,
} from '../../contracts/generated/plugins'

const WAITING_REFRESH_MS = 2000
const CATCH_UP_LIMIT_MS = 60_000

type Tone = 'success' | 'warning' | 'error' | 'info' | 'default'

function updateText(update: PluginReplicaBlockUpdateResponse): { label: string; tone: Tone; detail: string | null } {
  const version = update.version ? ` at v${update.version}` : ''
  switch (update.result) {
    case 'swapped':
      return update.refused.length > 0
        ? { label: `Swapped live${version}`, tone: 'warning', detail: `Except ${update.refused.join(', ')}, which another plugin holds.` }
        : { label: `Swapped live${version}`, tone: 'success', detail: null }
    case 'afterRestart':
      return { label: `After restart${version}`, tone: 'warning', detail: update.reason }
    case 'notSwapped':
      return { label: `Not swapped${version}`, tone: 'error', detail: update.reason }
    default:
      return { label: update.result, tone: 'default', detail: update.reason }
  }
}

function uninstallText(uninstall: PluginReplicaBlockUninstallResponse): { label: string; tone: Tone; detail: string | null } {
  switch (uninstall.result) {
    case 'waiting':
      return { label: 'Waiting for live runs', tone: 'info', detail: 'New starts that use the blocks are refused.' }
    case 'removed':
      return { label: 'Blocks removed', tone: 'success', detail: null }
    case 'kept':
      return {
        label: 'Kept until restart',
        tone: 'warning',
        detail: uninstall.reason
          ?? `${uninstall.runCount === 1 ? 'One live run used' : uninstall.runCount + ' live runs used'} them at the uninstall; new starts are refused until the restart.`,
      }
    case 'ended':
      return { label: 'Retirement ended', tone: 'default', detail: uninstall.reason }
    default:
      return { label: uninstall.result, tone: 'default', detail: uninstall.reason }
  }
}

function OutcomeCell({ text }: { text: { label: string; tone: Tone; detail: string | null } | null }) {
  if (text === null) {
    return <Typography variant="body2" color="textSecondary">None recorded</Typography>
  }
  return (
    <Stack spacing={0.5} sx={{ alignItems: 'flex-start' }}>
      <Chip size="small" label={text.label} color={text.tone} variant="outlined" />
      {text.detail && (
        <Typography variant="caption" color="textSecondary">
          {text.detail}
        </Typography>
      )}
    </Stack>
  )
}

function hasOutcome(row: PluginReplicaOutcomeResponse): boolean {
  return row.update !== null || row.uninstall !== null
}

function disagreementAmongReplicas(replicas: readonly PluginReplicaOutcomeResponse[]): string | null {
  const reporting = replicas.filter((row) => row.reported)
  const uninstallPending = reporting.some((row) => row.uninstall !== null) && reporting.some((row) => row.uninstall === null)
  const updatedVersions = new Set(reporting.filter((row) => row.uninstall === null).map((row) => row.update?.version ?? null))
  if (!uninstallPending && updatedVersions.size <= 1) return null
  return JSON.stringify(reporting.map((row) => [row.replicaId, row.uninstall !== null, row.update?.version ?? null]))
}

export function PluginReplicaOutcomesPanel({ pluginTypeId, runsPath }: { pluginTypeId: string; runsPath: string | null }) {
  const catchUp = useRef<{ disagreement: string; since: number } | null>(null)
  const outcomesQuery = useQuery({
    queryKey: queryKeys.pluginReplicaOutcomes(pluginTypeId),
    queryFn: ({ signal }) => apiClient.plugins.replicaOutcomes(pluginTypeId, signal),
    refetchInterval: (query) => {
      const replicas = query.state.data?.replicas ?? []
      if (replicas.some((row) => row.uninstall?.result === 'waiting')) return WAITING_REFRESH_MS
      const disagreement = disagreementAmongReplicas(replicas)
      if (disagreement === null) {
        catchUp.current = null
        return false
      }
      if (catchUp.current?.disagreement !== disagreement) catchUp.current = { disagreement, since: Date.now() }
      return Date.now() - catchUp.current.since < CATCH_UP_LIMIT_MS ? WAITING_REFRESH_MS : false
    },
  })

  if (outcomesQuery.error instanceof ApiError && outcomesQuery.error.status === 404) {
    return (
      <Typography variant="body2" color="textSecondary" sx={{ mt: 3 }} data-testid="replica-outcomes-unavailable">
        The per-replica block outcomes are not available on this replica.
      </Typography>
    )
  }

  if (outcomesQuery.isError) {
    return (
      <Alert severity="error" sx={{ mt: 3 }} data-testid="replica-outcomes-error">
        The per-replica block outcomes could not be loaded.
      </Alert>
    )
  }

  const outcomes = outcomesQuery.data
  if (!outcomes || (!outcomes.censusFault && !outcomes.replicas.some(hasOutcome))) {
    return null
  }

  return (
    <Paper variant="outlined" sx={{ p: 2, mt: 3 }} data-testid="replica-outcomes">
      <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Workflow blocks per replica</Typography>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
        What each replica did with this plugin&apos;s workflow blocks at its last update and at its uninstall.
      </Typography>
      {outcomes.censusFault && (
        <Alert severity="warning" sx={{ mb: 1 }}>
          The other replicas could not be listed ({outcomes.censusFault}); only this replica is shown.
        </Alert>
      )}
      <TableContainer>
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>Replica</TableCell>
              <TableCell>Last update</TableCell>
              <TableCell>Uninstall</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {outcomes.replicas.map((row) => (
              <TableRow key={row.replicaId}>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: '0.75rem', whiteSpace: 'nowrap' }}>
                  {row.replicaId}
                  {row.isServing && (
                    <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>this replica</Typography>
                  )}
                </TableCell>
                {row.reported ? (
                  <>
                    <TableCell><OutcomeCell text={row.update ? updateText(row.update) : null} /></TableCell>
                    <TableCell><OutcomeCell text={row.uninstall ? uninstallText(row.uninstall) : null} /></TableCell>
                  </>
                ) : (
                  <TableCell colSpan={2}>
                    <Typography variant="body2" color="textSecondary">
                      No report: the replica recorded nothing for this plugin, or has not reported yet.
                    </Typography>
                  </TableCell>
                )}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>
      {runsPath && outcomes.replicas.some((row) => row.uninstall?.result === 'kept' || row.uninstall?.result === 'waiting') && (
        <Link component={RouterLink} to={runsPath} sx={{ display: 'inline-block', mt: 1 }}>
          See the live runs that still use this plugin
        </Link>
      )}
    </Paper>
  )
}
