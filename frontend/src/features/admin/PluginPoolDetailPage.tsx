import { useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useNavigate, useParams } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Link from '@mui/material/Link'
import Menu from '@mui/material/Menu'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/apiErrors'
import { queryKeys } from '../../lib/queryKeys'
import { PageHeader } from '../../components/PageHeader'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { AlertList } from '../alerts/AlertList'
import { useAlerts } from '../alerts/useAlerts'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { WorkloadLogsPanel } from '../workloads/deployment/WorkloadLogsPanel'
import { workloadQueryKeys } from '../workloads/queryKeys'
import type { PluginPoolDetailsResponse, PluginPoolResponse } from '../../contracts/generated/plugins'
import type { WorkloadInstanceDetailResponse } from '../../contracts/generated/workloads'
import { PoolApplicationSection } from './PluginPoolDeployment'
import { PLUGIN_POOL_WORKLOAD_ID, usePluginPoolApplications } from './pluginPoolApplications'
import { PoolState } from './PoolState'
import { usePoolActions, type PoolAction, type PoolActionSet } from './poolActions'
import { PoolReplicaList } from './PoolReplicaList'

const LIST_PATH = '/app/admin/plugin-pools'
const UNKNOWN = 'Unknown'

function BackToList() {
  return <Link component={RouterLink} to={LIST_PATH}>Back to pools</Link>
}

function replicaFigure({ replicas, pool }: PluginPoolDetailsResponse): string {
  if (replicas === null) return UNKNOWN
  return `${replicas.filter((replica) => replica.state === 'Active').length} of ${pool.replicas}`
}

function instanceFigure({ instances, statesReadable }: PluginPoolDetailsResponse): string {
  if (instances.length === 0) return 'None'
  if (!statesReadable) return UNKNOWN
  const counts = new Map<string, number>()
  for (const instance of instances) {
    const state = instance.state?.toLowerCase() ?? (instance.enabled ? 'not reported' : 'disabled')
    counts.set(state, (counts.get(state) ?? 0) + 1)
  }
  return [...counts].map(([state, count]) => `${count} ${state}`).join(', ')
}

function replicaBuilds({ replicas }: PluginPoolDetailsResponse): string[] {
  const builds = (replicas ?? [])
    .filter((replica) => replica.state !== 'Dead')
    .map((replica) => replica.build)
    .filter((build) => build !== null)
  return [...new Set(builds)].sort((left, right) => left.localeCompare(right))
}

function Figure({ label, value }: { label: string; value: string }) {
  return (
    <Paper variant="outlined" sx={{ p: 1.5, minWidth: 0 }} data-testid={`figure-${label.toLowerCase().replaceAll(' ', '-')}`}>
      <Typography variant="caption" color="textSecondary">{label}</Typography>
      <Typography variant="h6" sx={{ overflowWrap: 'anywhere' }}>{value}</Typography>
    </Paper>
  )
}

function PoolPageActions({ actions }: { actions: PoolActionSet }) {
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  const primary = [actions.spread, actions.replicas].filter((action) => action !== null)
  const rare: PoolAction[] = [actions.defaultChange, actions.token, actions.remove]
  return (
    <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
      {primary.map((action) => (
        <Button
          key={action.ariaLabel}
          size="small"
          variant="outlined"
          disabled={action.disabled}
          title={action.title}
          aria-label={action.ariaLabel}
          onClick={action.run}
        >
          {action.label}
        </Button>
      ))}
      <Button size="small" aria-haspopup="menu" onClick={(event) => setAnchor(event.currentTarget)}>
        More actions
      </Button>
      <Menu anchorEl={anchor} open={anchor !== null} onClose={() => setAnchor(null)}>
        {rare.map((action) => (
          <MenuItem
            key={action.ariaLabel}
            disabled={action.disabled}
            title={action.title}
            aria-label={action.ariaLabel}
            sx={action.destructive ? { color: 'error.main' } : undefined}
            onClick={() => { setAnchor(null); action.run() }}
          >
            {action.label}
          </MenuItem>
        ))}
      </Menu>
    </Stack>
  )
}

function PoolHeader({ pool, actions }: { pool: PluginPoolResponse; actions: PoolActionSet | null }) {
  return (
    <>
      <PageHeader
        title={pool.name}
        subtitle={<Box component="span" sx={{ fontFamily: 'monospace' }}>{pool.id}</Box>}
        titleAction={
          <Stack direction="row" spacing={1} useFlexGap sx={{ ml: 1, flexWrap: 'wrap' }}>
            {pool.isDefault && <Chip size="small" color="primary" label="Default" />}
            <Chip size="small" variant="outlined" label={pool.connected ? 'Connected' : 'Not connected'} color={pool.connected ? 'success' : 'warning'} />
          </Stack>
        }
        primaryAction={actions ? <PoolPageActions actions={actions} /> : undefined}
      />
      <Box sx={{ mt: 1 }}>
        <PoolState pool={pool} />
      </Box>
    </>
  )
}

function usePoolAlerts(poolId: string) {
  const query = useAlerts({ boxId: 'plugins', state: 'Open', limit: 500 })
  return {
    alerts: query.data?.items.filter((alert) => alert.parameters.poolId === poolId),
    failed: query.error !== null,
  }
}

function PoolAlerts({ alerts, failed }: ReturnType<typeof usePoolAlerts>) {
  return (
    <>
      {failed && <Alert severity="warning" sx={{ mt: 2 }}>The alerts of this pool could not be read.</Alert>}
      {alerts && alerts.length > 0 && (
        <Box sx={{ mt: 2 }}>
          <AlertList alerts={alerts} />
        </Box>
      )}
    </>
  )
}

function PoolFigures({ details, openAlerts }: { details: PluginPoolDetailsResponse; openAlerts: number | undefined | null }) {
  const builds = replicaBuilds(details)
  return (
    <>
      <Box sx={{ mt: 2, display: 'grid', gap: 1, gridTemplateColumns: { xs: 'repeat(2, minmax(0, 1fr))', md: 'repeat(4, minmax(0, 1fr))' } }}>
        <Figure label="Replicas" value={replicaFigure(details)} />
        <Figure label="Instances" value={instanceFigure(details)} />
        <Figure label="Version" value={builds.join(', ') || (details.pool.build ?? UNKNOWN)} />
        {openAlerts === null ? null : <Figure label="Open alerts" value={openAlerts === undefined ? UNKNOWN : String(openAlerts)} />}
      </Box>
      {builds.length > 1 && (
        <Alert severity="warning" sx={{ mt: 2 }}>The replicas of this pool run different builds: {builds.join(', ')}.</Alert>
      )}
    </>
  )
}

function PoolSection({ title, children }: { title: string; children: ReactNode }) {
  return (
    <Paper variant="outlined" sx={{ p: 2, mt: 3 }} data-testid={`pool-section-${title.toLowerCase()}`}>
      <Typography variant="subtitle2" component="h2" sx={{ mb: 1 }}>{title}</Typography>
      {children}
    </Paper>
  )
}

function WorkloadCause({ instance }: { instance: WorkloadInstanceDetailResponse['instance'] }) {
  return (
    <Box sx={{ mt: 1.5, overflowWrap: 'anywhere' }}>
      {instance.stateReason !== 'None' && (
        <Typography variant="body2" color="textSecondary">Reason: {instance.stateReason}</Typography>
      )}
      {instance.stateMessage && <Typography variant="body2">{instance.stateMessage}</Typography>}
    </Box>
  )
}

function useReplicaChoice({ pool, replicas }: PluginPoolDetailsResponse) {
  const [chosen, setChosen] = useState<string>()
  const listed = pool.replicas > 1 ? replicas : null
  const hostNames = [...new Set(listed?.map((replica) => replica.hostName))]
  if (chosen === undefined && hostNames.length > 0) setChosen(hostNames[0])
  if (listed === null || chosen === undefined) return null
  const options = (hostNames.includes(chosen) ? hostNames : [...hostNames, chosen]).map((hostName) => ({
    hostName,
    gone: !listed.some((replica) => replica.hostName === hostName && replica.state !== 'Dead'),
  }))
  return { chosen, choose: setChosen, options }
}

function PoolDeployment({ details, canManage }: { details: PluginPoolDetailsResponse; canManage: boolean }) {
  const { pool } = details
  const choice = useReplicaChoice(details)
  const poolApplications = usePluginPoolApplications(true)
  const application = poolApplications.applications.find((candidate) => candidate.id === pool.applicationId) ?? null
  const workloadInstanceId = application?.workloads
    .find((candidate) => candidate.workloadId === PLUGIN_POOL_WORKLOAD_ID)?.workloadInstanceId
  const detailQuery = useQuery({
    queryKey: workloadQueryKeys.detail(workloadInstanceId ?? ''),
    queryFn: ({ signal }) => apiClient.workloads.detail(workloadInstanceId ?? '', signal),
    enabled: workloadInstanceId !== undefined,
    refetchInterval: 10_000,
    retry: false,
  })
  return (
    <>
      <PoolSection title="Deployment">
        {poolApplications.error && (
          <Alert severity="error" role="alert">
            The pool's deployment could not be read: {poolApplications.error.message}
          </Alert>
        )}
        <PoolApplicationSection pool={pool} application={application} applicationsLoaded={poolApplications.loaded} canManage={canManage} />
        {detailQuery.error && (
          <Alert severity="error" role="alert" sx={{ mt: 1.5 }}>
            The state of the deployment could not be read: {detailQuery.error.message}
          </Alert>
        )}
        {detailQuery.data && <WorkloadCause instance={detailQuery.data.instance} />}
      </PoolSection>
      {canManage && workloadInstanceId !== undefined && (
        <PoolSection title="Logs">
          {choice && (
            <TextField
              select
              size="small"
              label="Replica"
              value={choice.chosen}
              onChange={(event) => choice.choose(event.target.value)}
              sx={{ mb: 1.5, minWidth: 240, maxWidth: '100%' }}
            >
              {choice.options.map(({ hostName, gone }) => (
                <MenuItem key={hostName} value={hostName}>{gone ? `${hostName} (gone)` : hostName}</MenuItem>
              ))}
            </TextField>
          )}
          <WorkloadLogsPanel
            id={workloadInstanceId}
            provider={detailQuery.data?.instance.provider ?? null}
            replica={choice?.chosen}
            note={pool.replicas > 1 && !choice ? 'The log comes from one replica of the pool only.' : undefined}
            hideHeading
            hideSessionDiagnosticsHint
          />
        </PoolSection>
      )}
    </>
  )
}

function PoolPageContent({ details }: { details: PluginPoolDetailsResponse }) {
  const { pool } = details
  const navigate = useNavigate()
  const poolActions = usePoolActions({ onDeleted: () => navigate(LIST_PATH) })
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const poolAlerts = usePoolAlerts(pool.id)
  const canManage = usePermissions().includes('integrations.manage')

  return (
    <>
      <PoolHeader pool={pool} actions={canManage ? poolActions.actionsOf(pool) : null} />
      {!pluginInstallOn && <CapabilitySwitchedOffNotice sx={{ mt: 2 }} />}
      {poolActions.defaultError && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }}>{poolActions.defaultError.message}</Alert>
      )}
      {poolActions.spreadResultOf(pool.id)}
      <PoolAlerts {...poolAlerts} />
      <PoolFigures details={details} openAlerts={canManage ? poolAlerts.alerts?.length : null} />
      <PoolReplicaList details={details} />
      <PoolDeployment key={pool.id} details={details} canManage={canManage} />
      {poolActions.dialogs}
    </>
  )
}

export function PluginPoolDetailPage() {
  const id = useParams<{ id: string }>().id ?? ''
  const canView = useCanViewIntegrations()
  const detailsQuery = useQuery({
    queryKey: queryKeys.pluginPoolDetails(id),
    queryFn: ({ signal }) => apiClient.pluginPools.details(id, signal),
    enabled: canView && id !== '',
    refetchInterval: 10_000,
    retry: false,
  })

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin pool management is restricted</Typography>
        </Alert>
      </Box>
    )
  }

  if (detailsQuery.isLoading) {
    return (
      <Box sx={{ p: 3, display: 'flex', justifyContent: 'center' }}>
        <CircularProgress />
      </Box>
    )
  }

  if (detailsQuery.error instanceof ApiError && detailsQuery.error.errorCode === 'pool_unknown') {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Pool not found.</Typography>
          <BackToList />
        </Alert>
      </Box>
    )
  }

  return (
    <Box sx={{ p: 3 }}>
      <Button
        size="small"
        startIcon={<ArrowBackIcon />}
        component={RouterLink}
        to={LIST_PATH}
        sx={{ mb: 1, ml: -1 }}
      >
        Back to pools
      </Button>
      {detailsQuery.error && (
        <Alert severity="error" role="alert" sx={{ mb: 2 }}>
          <Typography variant="body2" sx={{ fontWeight: 600 }}>The pool is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{detailsQuery.error.message}</Typography>
        </Alert>
      )}
      {detailsQuery.data && <PoolPageContent details={detailsQuery.data} />}
    </Box>
  )
}
