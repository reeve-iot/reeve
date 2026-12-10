import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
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
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { featureKeys } from '../../contracts/featureKeys'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import { useIsCapabilityOn, useIsFeatureManaged, usePermissions } from '../auth/authStore'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { PoolSecretDialog } from './PoolSecretDialog'

const ID_MAX_LENGTH = 256
const NAME_MAX_LENGTH = 200
const DEFAULT_POOL_ID = 'default'
const MANAGED_TITLE = 'Managed by the deployment configuration'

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
    ...pools.filter((p) => p.id === DEFAULT_POOL_ID),
    ...pools.filter((p) => p.id !== DEFAULT_POOL_ID).sort(byId),
  ]
}

function PoolState({ pool }: { pool: PluginPoolResponse }) {
  if (!pool.connectsFromOutside) {
    return (
      <Typography variant="body2" color="textSecondary">
        The backend runs this pool.
        {pool.connected && pool.build ? <> Build {pool.build}.</> : null}
      </Typography>
    )
  }
  if (pool.connected) {
    return (
      <Typography variant="body2" color="textSecondary">
        Connected since <Timestamp value={pool.since} />
        {pool.build ? <>. Build {pool.build}.</> : null}
      </Typography>
    )
  }
  if (pool.since) {
    return (
      <Typography variant="body2" color="textSecondary">
        Not connected since <Timestamp value={pool.since} />
      </Typography>
    )
  }
  return (
    <Typography variant="body2" color="textSecondary">
      Has not connected since the backend started
    </Typography>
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
            helperText="Lowercase letters, digits and hyphens, up to 63 characters."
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
  const queryClient = useQueryClient()

  const [addOpen, setAddOpen] = useState(false)
  const [secret, setSecret] = useState<IssuedSecret | null>(null)
  const [rotateTarget, setRotateTarget] = useState<PluginPoolResponse | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<PluginPoolResponse | null>(null)

  const poolsQuery = useQuery({
    queryKey: queryKeys.pluginPools,
    queryFn: ({ signal }) => apiClient.pluginPools.list(signal),
    enabled: canManage,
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
  const writeTitle = !pluginInstallOn ? CAPABILITY_SWITCHED_OFF_TITLE : managed ? MANAGED_TITLE : undefined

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

      {poolsQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center' }}><CircularProgress /></Box>
      )}

      {poolsQuery.error && (
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Pools are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{poolsQuery.error.message}</Typography>
        </Alert>
      )}

      <Stack spacing={2} sx={{ mt: 2 }}>
        {pools.map((pool) => (
          <Paper key={pool.id} variant="outlined" sx={{ p: 2 }} data-testid={`pool-${pool.id}`}>
            <Stack direction="row" spacing={2} sx={{ alignItems: 'flex-start', justifyContent: 'space-between' }}>
              <Box>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>{pool.name}</Typography>
                  {pool.connectsFromOutside
                    ? <Chip size="small" variant="outlined" label={pool.connected ? 'Connected' : 'Not connected'} color={pool.connected ? 'success' : 'warning'} />
                    : <Chip size="small" variant="outlined" label="Run by the backend" />}
                </Stack>
                <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>{pool.id}</Typography>
                <PoolState pool={pool} />
              </Box>
              {pool.connectsFromOutside && (
                <Stack direction="row" spacing={1}>
                  <Button
                    size="small"
                    variant="outlined"
                    disabled={!canChange}
                    title={writeTitle}
                    aria-label={`New token for ${pool.name}`}
                    onClick={() => { rotateMutation.reset(); setRotateTarget(pool) }}
                  >
                    New token
                  </Button>
                  <Button
                    size="small"
                    color="error"
                    disabled={!canChange}
                    title={writeTitle}
                    aria-label={`Delete ${pool.name}`}
                    onClick={() => { deleteMutation.reset(); setDeleteTarget(pool) }}
                  >
                    Delete
                  </Button>
                </Stack>
              )}
            </Stack>
          </Paper>
        ))}
      </Stack>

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
        message={`Delete the pool ${deleteTarget?.id ?? ''}? Its live session ends. This cannot be undone.`}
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
