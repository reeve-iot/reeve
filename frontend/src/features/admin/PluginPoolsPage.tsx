import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import Link from '@mui/material/Link'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { PageHeader } from '../../components/PageHeader'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import type { PluginPoolResponse, PluginPoolTypeResponse } from '../../contracts/generated/plugins'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { DeployPoolDialog, PoolApplicationSection, PoolsUpdateSection } from './PluginPoolDeployment'
import { PoolState } from './PoolState'
import { usePoolActions, type PoolActionSet } from './poolActions'
import { poolPagePath } from './poolPagePath'
import { usePluginPoolApplications } from './pluginPoolApplications'
import { NO_PLUGIN_POOL_TEXT } from './NoPluginPoolNotice'

const NO_OTHER_POOL_TITLE = 'No other pool exists'
const NO_POOL_TITLE = 'No pool exists'
const NO_DEFAULT_TEXT = 'No pool is the default: each native plugin install names its pool.'

function withPool(pools: PluginPoolResponse[] | undefined, pool: PluginPoolResponse): PluginPoolResponse[] {
  const rest = (pools ?? []).filter((p) => p.id !== pool.id)
  return [...rest, pool]
}

function sortedPools(pools: PluginPoolResponse[]): PluginPoolResponse[] {
  const byId = (a: PluginPoolResponse, b: PluginPoolResponse) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0)
  return [
    ...pools.filter((p) => p.isDefault),
    ...pools.filter((p) => !p.isDefault).sort(byId),
  ]
}

function PoolReplicas({ pool }: { pool: PluginPoolResponse }) {
  return (
    <Typography variant="body2" color="textSecondary" data-testid={`pool-${pool.id}-replicas`}>
      {pool.replicas === 1 ? '1 replica' : `${pool.replicas} replicas`}
      {pool.activeReplicas !== null ? `, ${pool.activeReplicas} of ${pool.replicas} active` : null}
    </Typography>
  )
}

interface MoveTypeDialogProps {
  type: PluginPoolTypeResponse
  targets: PluginPoolResponse[]
  unplaced: boolean
  onClose: () => void
  onMoved: () => void
}

function MoveTypeDialog({ type, targets, unplaced, onClose, onMoved }: MoveTypeDialogProps) {
  const [target, setTarget] = useState('')
  const typeName = type.displayName ?? type.pluginTypeId

  const mutation = useMutation({
    mutationFn: () => apiClient.pluginPools.assign(target, type.pluginTypeId),
    onSuccess: onMoved,
    onError: () => undefined,
  })

  const close = () => {
    mutation.reset()
    onClose()
  }

  return (
    <Dialog open onClose={mutation.isPending ? undefined : close} maxWidth="sm" fullWidth aria-labelledby="move-type-title">
      <DialogTitle id="move-type-title">{unplaced ? 'Assign' : 'Move'} {typeName}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="textSecondary">
            {unplaced
              ? 'The type\'s instances start in the chosen pool.'
              : 'The type\'s instances are reloaded in the chosen pool. A version that was installed and not yet reloaded becomes the running one.'}
          </Typography>
          <FormControl size="small" fullWidth>
            <InputLabel id="move-type-target-label">Target pool</InputLabel>
            <Select
              labelId="move-type-target-label"
              label="Target pool"
              value={target}
              onChange={(e) => setTarget(e.target.value)}
            >
              {targets.map((pool) => (
                <MenuItem key={pool.id} value={pool.id}>
                  {pool.name} ({pool.id}){type.python && pool.python ? ` - ${pool.python}` : ''}
                </MenuItem>
              ))}
            </Select>
          </FormControl>
          {type.python && (
            <Typography variant="body2" color="textSecondary">{typeName} runs on {type.python}.</Typography>
          )}
          {mutation.isError && <Alert severity="error" role="alert">{mutation.error.message}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={close} variant="outlined" disabled={mutation.isPending}>Cancel</Button>
        <Button onClick={() => mutation.mutate()} variant="contained" disabled={target === '' || mutation.isPending}>
          {unplaced ? 'Assign' : 'Move'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function PoolTypes({
  poolId,
  types,
  canChange,
  hasTarget,
  noTargetTitle,
  writeTitle,
  actionLabel,
  onAct,
}: {
  poolId: string | null
  types: PluginPoolTypeResponse[]
  canChange: boolean
  hasTarget: boolean
  noTargetTitle: string
  writeTitle: string | undefined
  actionLabel: 'Move' | 'Assign'
  onAct: ((type: PluginPoolTypeResponse) => void) | null
}) {
  if (types.length === 0) return null
  return (
    <Stack spacing={1.5} sx={{ mt: 2 }}>
      {types.map((type) => {
        const typeName = type.displayName ?? type.pluginTypeId
        return (
          <Box key={type.pluginTypeId} data-testid={`type-${poolId ?? 'unplaced'}-${type.pluginTypeId}`}>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
              <Box>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>{typeName}</Typography>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
                  {type.pluginTypeId}
                </Typography>
                {type.python && (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>Runs on {type.python}</Typography>
                )}
              </Box>
              {onAct ? (
                <Button
                  size="small"
                  variant="outlined"
                  disabled={!canChange || !hasTarget}
                  title={writeTitle ?? (hasTarget ? undefined : noTargetTitle)}
                  aria-label={`${actionLabel} ${typeName}`}
                  onClick={() => onAct(type)}
                >
                  {actionLabel}
                </Button>
              ) : null}
            </Stack>
            {type.pythonRefusal && <Alert severity="warning" sx={{ mt: 1 }}>{type.pythonRefusal}</Alert>}
            <Stack component="ul" spacing={0.5} sx={{ listStyle: 'none', m: 0, mt: 0.5, p: 0, pl: 2 }}>
              {type.instances.map((instance) => (
                <li key={instance.instanceId} data-testid={`instance-${instance.instanceId}`}>
                  <Typography variant="body2" component="span">{instance.name}</Typography>
                  {instance.runningPoolId === null ? (
                    <Typography variant="body2" color="textSecondary" component="span"> Not running</Typography>
                  ) : instance.runningPoolId !== poolId ? (
                    <Typography variant="body2" color="warningText" component="span">
                      {' '}Runs in {instance.runningPoolId}
                    </Typography>
                  ) : null}
                </li>
              ))}
            </Stack>
          </Box>
        )
      })}
    </Stack>
  )
}

function PoolActionButtons({ actions }: { actions: PoolActionSet }) {
  const shown = [actions.defaultChange, actions.replicas, actions.spread, actions.token, actions.remove]
  return (
    <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: { xs: 'wrap', md: 'nowrap' } }}>
      {shown.filter((action) => action !== null).map((action) => (
        <Button
          key={action.ariaLabel}
          size="small"
          variant={action.destructive ? 'text' : 'outlined'}
          color={action.destructive ? 'error' : 'primary'}
          disabled={action.disabled}
          title={action.title}
          aria-label={action.ariaLabel}
          onClick={action.run}
        >
          {action.label}
        </Button>
      ))}
    </Stack>
  )
}

export function PluginPoolsPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const canView = useCanViewIntegrations()
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const canChange = pluginInstallOn
  const queryClient = useQueryClient()

  const [deployOpen, setDeployOpen] = useState(false)
  const [moving, setMoving] = useState<{ type: PluginPoolTypeResponse; pool: PluginPoolResponse | null } | null>(null)

  const poolsQuery = useQuery({
    queryKey: queryKeys.pluginPools,
    queryFn: ({ signal }) => apiClient.pluginPools.list(signal),
    enabled: canView,
    refetchInterval: 10_000,
  })

  const unplacedQuery = useQuery({
    queryKey: queryKeys.pluginPoolsUnplaced,
    queryFn: ({ signal }) => apiClient.pluginPools.listUnplaced(signal),
    enabled: canView,
    refetchInterval: 10_000,
  })

  const poolApplications = usePluginPoolApplications(canView)

  const markStale = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools, refetchType: 'none' })
  }

  const poolActions = usePoolActions()

  const handleDeployed = (pool: PluginPoolResponse) => {
    queryClient.setQueryData<PluginPoolResponse[]>(queryKeys.pluginPools, (old) => withPool(old, pool))
    markStale()
    void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
    setDeployOpen(false)
  }

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin pool management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role includes neither the integrations.view nor the integrations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  const pools = sortedPools(poolsQuery.data ?? [])
  const unplacedTypes = unplacedQuery.data ?? []
  const poolsLoaded = poolsQuery.data !== undefined
  const noPool = poolsLoaded && pools.length === 0
  const noDefault = pools.length > 0 && !pools.some((p) => p.isDefault)
  const writeTitle = !pluginInstallOn ? CAPABILITY_SWITCHED_OFF_TITLE : undefined

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
      <PageHeader
        title="Pools"
        subtitle="Plugin hosts that Reeve deploys and that run plugin types."
        primaryAction={canManage ? (
          <Button
            variant="contained"
            size="small"
            startIcon={<AddIcon />}
            disabled={!canChange}
            title={writeTitle}
            onClick={() => setDeployOpen(true)}
          >
            Deploy pool
          </Button>
        ) : undefined}
      />

      {!pluginInstallOn && <CapabilitySwitchedOffNotice sx={{ my: 2 }} />}
      {noPool && (
        <Alert severity="info" sx={{ my: 2 }} data-testid="pools-none-notice">{NO_PLUGIN_POOL_TEXT}</Alert>
      )}
      {noDefault && (
        <Alert severity="info" sx={{ my: 2 }} data-testid="pools-no-default-notice">{NO_DEFAULT_TEXT}</Alert>
      )}

      {canManage ? <PoolsUpdateSection applications={poolApplications.applications} /> : null}

      {poolsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center' }}><CircularProgress /></Box>
      )}

      {poolApplications.error && (
        <Alert severity="error" role="alert" sx={{ my: 2 }}>
          The pools' deployments could not be read: {poolApplications.error.message}
        </Alert>
      )}

      {poolsQuery.error && (
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Pools are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{poolsQuery.error.message}</Typography>
        </Alert>
      )}

      {unplacedTypes.length > 0 && (
        <Paper variant="outlined" sx={{ p: 2, mt: 2 }} data-testid="unplaced-types">
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Not assigned to a pool</Typography>
          <Typography variant="body2" color="textSecondary">
            These plugin types do not run until they are assigned to a pool.
          </Typography>
          <PoolTypes
            poolId={null}
            types={unplacedTypes}
            canChange={canChange}
            hasTarget={pools.length > 0}
            noTargetTitle={NO_POOL_TITLE}
            writeTitle={writeTitle}
            actionLabel="Assign"
            onAct={canManage ? (type) => setMoving({ type, pool: null }) : null}
          />
        </Paper>
      )}

      {poolActions.defaultError && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }} data-testid="pool-default-error">
          {poolActions.defaultError.message}
        </Alert>
      )}

      <Stack spacing={2} sx={{ mt: 2 }}>
        {pools.map((pool) => (
          <Paper key={pool.id} variant="outlined" sx={{ p: 2 }} data-testid={`pool-${pool.id}`}>
            <Stack direction="row" spacing={2} useFlexGap sx={{ flexWrap: { xs: 'wrap', md: 'nowrap' }, alignItems: 'flex-start', justifyContent: 'space-between' }}>
              <Box>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                    <Link component={RouterLink} to={poolPagePath(pool.id)}>{pool.name}</Link>
                  </Typography>
                  {pool.isDefault && <Chip size="small" color="primary" label="Default" />}
                  <Chip size="small" variant="outlined" label={pool.connected ? 'Connected' : 'Not connected'} color={pool.connected ? 'success' : 'warning'} />
                </Stack>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>{pool.id}</Typography>
                <PoolState pool={pool} />
                <PoolReplicas pool={pool} />
              </Box>
              {canManage ? <PoolActionButtons actions={poolActions.actionsOf(pool)} /> : null}
            </Stack>
            {poolActions.spreadResultOf(pool.id)}
            <PoolApplicationSection
              pool={pool}
              application={poolApplications.applications.find((candidate) => candidate.id === pool.applicationId) ?? null}
              applicationsLoaded={poolApplications.loaded}
              canManage={canManage}
            />
            <PoolTypes
              poolId={pool.id}
              types={pool.types ?? []}
              canChange={canChange}
              hasTarget={pools.length > 1}
              noTargetTitle={NO_OTHER_POOL_TITLE}
              writeTitle={writeTitle}
              actionLabel="Move"
              onAct={canManage ? (type) => setMoving({ type, pool }) : null}
            />
          </Paper>
        ))}
      </Stack>

      {moving && (
        <MoveTypeDialog
          type={moving.type}
          targets={pools.filter((p) => p.id !== moving.pool?.id)}
          unplaced={moving.pool === null}
          onClose={() => setMoving(null)}
          onMoved={() => {
            setMoving(null)
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
          }}
        />
      )}

      {canManage ? (
        <DeployPoolDialog
          open={deployOpen}
          type={poolApplications.type}
          onClose={() => setDeployOpen(false)}
          onDeployed={handleDeployed}
        />
      ) : null}

      {poolActions.dialogs}
    </Box>
  )
}
