import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'
import { ManagedFeatureNotice, MANAGED_FEATURE_TITLE } from '../../components/ManagedFeatureNotice'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { featureKeys } from '../../contracts/featureKeys'
import type { PluginPoolResponse, PluginPoolTypeResponse } from '../../contracts/generated/plugins'
import { useIsCapabilityOn, useIsFeatureManaged, usePermissions } from '../auth/authStore'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { PoolSecretDialog } from './PoolSecretDialog'
import { NO_PLUGIN_POOL_TEXT } from './NoPluginPoolNotice'

const ID_MAX_LENGTH = 256
const NAME_MAX_LENGTH = 200
const NO_OTHER_POOL_TITLE = 'No other pool exists'
const NO_POOL_TITLE = 'No pool exists'
const NO_DEFAULT_TEXT = 'No pool is the default: each native plugin install names its pool.'
const DELETE_DEFAULT_TEXT =
  'This pool is the default. After it is deleted no pool is the default, and installing a native plugin needs a pool chosen in the install dialog.'

interface IssuedSecret {
  poolId: string
  token: string
  rotated: boolean
}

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

function presentLabel(pool: PluginPoolResponse): string {
  return pool.connectsFromOutside ? 'Connected' : 'Running'
}

function absentLabel(pool: PluginPoolResponse): string {
  return pool.connectsFromOutside ? 'Not connected' : 'Not running'
}

function PoolState({ pool }: { pool: PluginPoolResponse }) {
  return (
    <>
      {!pool.connectsFromOutside && (
        <Typography variant="body2" color="textSecondary">The backend runs this pool.</Typography>
      )}
      {pool.hostReplicaId && (
        <Typography variant="body2" color="textSecondary">Hosted by replica {pool.hostReplicaId}</Typography>
      )}
      {pool.connected ? (
        <Typography variant="body2" color="textSecondary">
          {presentLabel(pool)} since <Timestamp value={pool.since} />
          {pool.build ? <>. Build {pool.build}.</> : null}
        </Typography>
      ) : pool.since ? (
        <Typography variant="body2" color="textSecondary">
          {absentLabel(pool)} since <Timestamp value={pool.since} />
        </Typography>
      ) : pool.connectsFromOutside ? (
        <Typography variant="body2" color="textSecondary">
          Has not connected since the backend started
        </Typography>
      ) : (
        <Typography variant="body2" color="textSecondary">
          Not running since the backend started
        </Typography>
      )}
    </>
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
                <MenuItem key={pool.id} value={pool.id}>{pool.name} ({pool.id})</MenuItem>
              ))}
            </Select>
          </FormControl>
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
  onAct: (type: PluginPoolTypeResponse) => void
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
              </Box>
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
            </Stack>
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
                  {instance.moveRefusal ? (
                    <Typography variant="body2" color="textSecondary">{instance.moveRefusal}</Typography>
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

interface AddPoolDialogProps {
  open: boolean
  onClose: () => void
  onCreated: (pool: PluginPoolResponse, token: string) => void
}

function AddPoolDialog({ open, onClose, onCreated }: AddPoolDialogProps) {
  const [id, setId] = useState('')
  const [name, setName] = useState('')

  const mutation = useMutation({
    mutationFn: async () => {
      const created = await apiClient.pluginPools.create({ id: id.trim(), name: name.trim() })
      onCreated(created.pool, created.token)
      return created.pool
    },
    onSuccess: () => {
      setId('')
      setName('')
      mutation.reset()
    },
    onError: () => undefined,
  })

  const close = () => {
    mutation.reset()
    onClose()
  }

  const canSubmit = id.trim() !== '' && name.trim() !== '' && !mutation.isPending

  return (
    <Dialog open={open} onClose={mutation.isPending ? undefined : close} maxWidth="sm" fullWidth>
      <DialogTitle>Add pool</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <Typography variant="body2" color="textSecondary">
            A pool is a plugin host you run as a separate container. Adding one gives you a token to start
            it with.
          </Typography>
          <TextField
            label="Pool id"
            size="small"
            fullWidth
            value={id}
            onChange={(e) => setId(e.target.value)}
            helperText="Lowercase letters, digits and hyphens, up to 63 characters, beginning and ending with a letter or digit."
            slotProps={{ htmlInput: { maxLength: ID_MAX_LENGTH, spellCheck: false, autoCapitalize: 'none' } }}
          />
          <TextField
            label="Pool name"
            size="small"
            fullWidth
            value={name}
            onChange={(e) => setName(e.target.value)}
            slotProps={{ htmlInput: { maxLength: NAME_MAX_LENGTH } }}
          />
          {mutation.isError && <Alert severity="error" role="alert">{mutation.error.message}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={close} variant="outlined" disabled={mutation.isPending}>Cancel</Button>
        <Button onClick={() => mutation.mutate()} variant="contained" disabled={!canSubmit}>
          Add
        </Button>
      </DialogActions>
    </Dialog>
  )
}

export function PluginPoolsPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const managed = useIsFeatureManaged(featureKeys.pluginPools)
  const canChange = pluginInstallOn && !managed
  const canRevoke = !managed
  const queryClient = useQueryClient()

  const [addOpen, setAddOpen] = useState(false)
  const [secret, setSecret] = useState<IssuedSecret | null>(null)
  const [rotateTarget, setRotateTarget] = useState<PluginPoolResponse | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<PluginPoolResponse | null>(null)
  const [moving, setMoving] = useState<{ type: PluginPoolTypeResponse; pool: PluginPoolResponse | null } | null>(null)

  const poolsQuery = useQuery({
    queryKey: queryKeys.pluginPools,
    queryFn: ({ signal }) => apiClient.pluginPools.list(signal),
    enabled: canManage,
    refetchInterval: 10_000,
  })

  const unplacedQuery = useQuery({
    queryKey: queryKeys.pluginPoolsUnplaced,
    queryFn: ({ signal }) => apiClient.pluginPools.listUnplaced(signal),
    enabled: canManage,
    refetchInterval: 10_000,
  })

  const markStale = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools, refetchType: 'none' })
  }

  const rotateMutation = useMutation({
    mutationFn: async (poolId: string) => {
      const rotated = await apiClient.pluginPools.rotateToken(poolId)
      setSecret({ poolId, token: rotated.token, rotated: true })
    },
    onSuccess: () => setRotateTarget(null),
    onError: () => undefined,
  })

  const deleteMutation = useMutation({
    mutationFn: (poolId: string) => apiClient.pluginPools.remove(poolId),
    onSuccess: (_result, poolId) => {
      queryClient.setQueryData<PluginPoolResponse[]>(queryKeys.pluginPools, (old) =>
        (old ?? []).filter((p) => p.id !== poolId))
      markStale()
      setDeleteTarget(null)
    },
    onError: () => undefined,
  })

  const defaultMutation = useMutation({
    mutationFn: (change: { poolId: string; makeDefault: boolean }) =>
      change.makeDefault
        ? apiClient.pluginPools.setDefault(change.poolId)
        : apiClient.pluginPools.clearDefault(change.poolId),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools })
    },
    onError: () => undefined,
  })

  const handleCreated = (pool: PluginPoolResponse, token: string) => {
    queryClient.setQueryData<PluginPoolResponse[]>(queryKeys.pluginPools, (old) => withPool(old, pool))
    markStale()
    setSecret({ poolId: pool.id, token, rotated: false })
    setAddOpen(false)
  }

  const closeSecret = () => {
    setSecret(null)
    rotateMutation.reset()
  }

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin pool management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include integrations.manage permission.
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
  const writeTitle = !pluginInstallOn ? CAPABILITY_SWITCHED_OFF_TITLE : managed ? MANAGED_FEATURE_TITLE : undefined
  const revokeTitle = managed ? MANAGED_FEATURE_TITLE : undefined

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
      <PageHeader
        title="Pools"
        subtitle="Plugin hosts that run plugin types, and the tokens they connect with."
        primaryAction={
          <Button
            variant="contained"
            size="small"
            startIcon={<AddIcon />}
            disabled={!canChange}
            title={writeTitle}
            onClick={() => setAddOpen(true)}
          >
            Add pool
          </Button>
        }
      />

      {!pluginInstallOn && <CapabilitySwitchedOffNotice sx={{ my: 2 }} />}
      {managed && <ManagedFeatureNotice sx={{ my: 2 }} />}
      {noPool && (
        <Alert severity="info" sx={{ my: 2 }} data-testid="pools-none-notice">{NO_PLUGIN_POOL_TEXT}</Alert>
      )}
      {noDefault && (
        <Alert severity="info" sx={{ my: 2 }} data-testid="pools-no-default-notice">{NO_DEFAULT_TEXT}</Alert>
      )}

      {poolsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center' }}><CircularProgress /></Box>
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
            onAct={(type) => setMoving({ type, pool: null })}
          />
        </Paper>
      )}

      {defaultMutation.isError && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }} data-testid="pool-default-error">
          {defaultMutation.error.message}
        </Alert>
      )}

      <Stack spacing={2} sx={{ mt: 2 }}>
        {pools.map((pool) => (
          <Paper key={pool.id} variant="outlined" sx={{ p: 2 }} data-testid={`pool-${pool.id}`}>
            <Stack direction="row" spacing={2} sx={{ alignItems: 'flex-start', justifyContent: 'space-between' }}>
              <Box>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>{pool.name}</Typography>
                  {pool.isDefault && <Chip size="small" color="primary" label="Default" />}
                  <Chip size="small" variant="outlined" label={pool.connected ? presentLabel(pool) : absentLabel(pool)} color={pool.connected ? 'success' : 'warning'} />
                </Stack>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>{pool.id}</Typography>
                <PoolState pool={pool} />
              </Box>
              <Stack direction="row" spacing={1}>
                {pool.isDefault ? (
                  <Button
                    size="small"
                    variant="outlined"
                    disabled={!canRevoke || defaultMutation.isPending}
                    title={revokeTitle}
                    aria-label={`Clear default ${pool.name}`}
                    onClick={() => defaultMutation.mutate({ poolId: pool.id, makeDefault: false })}
                  >
                    Clear default
                  </Button>
                ) : (
                  <Button
                    size="small"
                    variant="outlined"
                    disabled={!canChange || defaultMutation.isPending}
                    title={writeTitle}
                    aria-label={`Make ${pool.name} the default`}
                    onClick={() => defaultMutation.mutate({ poolId: pool.id, makeDefault: true })}
                  >
                    Make default
                  </Button>
                )}
                <Button
                  size="small"
                  variant="outlined"
                  disabled={!canRevoke}
                  title={revokeTitle}
                  aria-label={`New token for ${pool.name}`}
                  onClick={() => { rotateMutation.reset(); setRotateTarget(pool) }}
                >
                  New token
                </Button>
                <Button
                  size="small"
                  color="error"
                  disabled={!canRevoke}
                  title={revokeTitle}
                  aria-label={`Delete ${pool.name}`}
                  onClick={() => { deleteMutation.reset(); setDeleteTarget(pool) }}
                >
                  Delete
                </Button>
              </Stack>
            </Stack>
            <PoolTypes
              poolId={pool.id}
              types={pool.types ?? []}
              canChange={canChange}
              hasTarget={pools.length > 1}
              noTargetTitle={NO_OTHER_POOL_TITLE}
              writeTitle={writeTitle}
              actionLabel="Move"
              onAct={(type) => setMoving({ type, pool })}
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
          }}
        />
      )}

      <AddPoolDialog open={addOpen} onClose={() => setAddOpen(false)} onCreated={handleCreated} />

      <ConfirmDialog
        open={rotateTarget !== null}
        title="New token"
        message={`A new token ends the live session of the pool ${rotateTarget?.id ?? ''} and the old token stops working. Start the pool again with the new token.`}
        confirmLabel="Create new token"
        destructive={false}
        busy={rotateMutation.isPending}
        onConfirm={() => { if (rotateTarget) rotateMutation.mutate(rotateTarget.id) }}
        onCancel={() => { rotateMutation.reset(); setRotateTarget(null) }}
      >
        {rotateMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 2 }}>{rotateMutation.error.message}</Alert>
        )}
      </ConfirmDialog>

      <ConfirmDialog
        open={deleteTarget !== null}
        title="Delete pool"
        message={`Delete the pool ${deleteTarget?.id ?? ''}? Its live session ends. This cannot be undone.${deleteTarget?.isDefault ? ` ${DELETE_DEFAULT_TEXT}` : ''}`}
        confirmLabel="Delete"
        busy={deleteMutation.isPending}
        onConfirm={() => { if (deleteTarget) deleteMutation.mutate(deleteTarget.id) }}
        onCancel={() => { deleteMutation.reset(); setDeleteTarget(null) }}
      >
        {deleteMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 2 }}>{deleteMutation.error.message}</Alert>
        )}
      </ConfirmDialog>

      {secret && (
        <PoolSecretDialog
          poolId={secret.poolId}
          token={secret.token}
          rotated={secret.rotated}
          onDone={closeSecret}
        />
      )}
    </Box>
  )
}
