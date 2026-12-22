import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import Grid from '@mui/material/Grid'
import InputLabel from '@mui/material/InputLabel'
import LinearProgress from '@mui/material/LinearProgress'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn, useIsFeatureManaged, usePermissions } from '../auth/authStore'
import { featureKeys } from '../../contracts/featureKeys'
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { PageHeader } from '../../components/PageHeader'
import { isFeatureManagedCode } from '../../lib/apiErrors'
import { pluralize } from '../../lib/plural'
import {
  objectStorageProviderNamePattern,
  type ObjectStorageMigrationState,
  type SaveObjectStorageProviderRequest,
} from '../../contracts/storageContracts'
import {
  type ObjectStorageBackendState,
  type ObjectStorageProvider,
} from '../../contracts/generated/identity'

interface ProviderForm {
  name: string
  kind: 'filesystem' | 's3'
  rootPath: string
  endpoint: string
  region: string
  bucket: string
  accessKey: string
  secretKey: string
  prefix: string
  forcePathStyle: boolean
}

const emptyForm: ProviderForm = {
  name: '',
  kind: 's3',
  rootPath: '',
  endpoint: '',
  region: 'us-east-1',
  bucket: '',
  accessKey: '',
  secretKey: '',
  prefix: '',
  forcePathStyle: false,
}

type ProviderDialog = { mode: 'add' } | { mode: 'edit'; provider: ObjectStorageProvider }

function formOf(provider: ObjectStorageProvider): ProviderForm {
  return {
    name: provider.name,
    kind: provider.kind === 'filesystem' ? 'filesystem' : 's3',
    rootPath: provider.rootPath ?? '',
    endpoint: provider.endpoint ?? '',
    region: provider.region ?? 'us-east-1',
    bucket: provider.bucket ?? '',
    accessKey: provider.accessKey ?? '',
    secretKey: '',
    prefix: provider.prefix ?? '',
    forcePathStyle: provider.forcePathStyle,
  }
}

function requestOf(form: ProviderForm, adding: boolean): SaveObjectStorageProviderRequest {
  const base: SaveObjectStorageProviderRequest = { forcePathStyle: form.forcePathStyle }
  if (adding) {
    base.name = form.name.trim()
    base.kind = form.kind
  }
  if (form.kind === 'filesystem') {
    return { ...base, rootPath: form.rootPath.trim() }
  }
  return {
    ...base,
    bucket: form.bucket.trim(),
    region: form.region.trim(),
    endpoint: form.endpoint.trim(),
    accessKey: form.accessKey.trim(),
    secretKey: form.secretKey.length > 0 ? form.secretKey : undefined,
    prefix: form.prefix.trim(),
  }
}

function isFormComplete(form: ProviderForm, adding: boolean): boolean {
  if (adding && !objectStorageProviderNamePattern.test(form.name.trim())) return false
  if (form.kind === 'filesystem') return form.rootPath.trim().length > 0
  return (
    form.bucket.trim().length > 0 &&
    form.accessKey.trim().length > 0 &&
    form.region.trim().length > 0 &&
    (!adding || form.secretKey.length > 0)
  )
}

function locationOf(provider: ObjectStorageProvider): string {
  if (provider.kind === 'filesystem') return provider.rootPath ?? ''
  if (provider.kind === 's3') {
    const prefix = provider.prefix ? `/${provider.prefix}` : ''
    return `${provider.bucket ?? ''}${prefix}${provider.endpoint ? ' @ ' + provider.endpoint : ''}`
  }
  return 'Built in'
}

function errorText(err: unknown): string {
  return err instanceof Error ? err.message : String(err)
}

type MigrationStatus = ObjectStorageMigrationState['status']

function isActiveMigrationStatus(status: MigrationStatus | undefined): boolean {
  return status === 'pending' || status === 'copying'
}

function migrationErrorOf(migration: ObjectStorageMigrationState): string | null {
  if (migration.error) return migration.error
  return migration.status === 'failed' ? 'The migration did not finish. Start it again.' : null
}

function migrationChipColor(status: MigrationStatus): 'success' | 'error' | 'primary' {
  if (status === 'done') return 'success'
  if (status === 'failed') return 'error'
  return 'primary'
}

type SetProviderField = <K extends keyof ProviderForm>(key: K, value: ProviderForm[K]) => void

function renderProviderFormFields(form: ProviderForm, adding: boolean, setField: SetProviderField) {
  return (
    <>
        {adding ? (
          <>
            <TextField
              label="Name"
              size="small"
              fullWidth
              value={form.name}
              onChange={(e) => setField('name', e.target.value)}
              error={form.name.trim().length > 0 && !objectStorageProviderNamePattern.test(form.name.trim())}
              helperText={
                form.name.trim().length > 0 && !objectStorageProviderNamePattern.test(form.name.trim())
                  ? 'Use lowercase letters, digits and hyphens, starting with a letter or digit, up to 63 characters.'
                  : 'Lowercase letters, digits and hyphens.'
              }
              required
            />
            <FormControl size="small" fullWidth>
              <InputLabel id="provider-kind-label">Kind</InputLabel>
              <Select
                labelId="provider-kind-label"
                label="Kind"
                value={form.kind}
                onChange={(e) => setField('kind', e.target.value as ProviderForm['kind'])}
              >
                <MenuItem value="s3">s3</MenuItem>
                <MenuItem value="filesystem">filesystem</MenuItem>
              </Select>
            </FormControl>
          </>
        ) : null}
        {form.kind === 'filesystem' ? (
          <TextField
            label="Filesystem root path"
            size="small"
            fullWidth
            value={form.rootPath}
            onChange={(e) => setField('rootPath', e.target.value)}
            helperText="Absolute path to a writable directory on the host (e.g. /var/lib/reeve/object-storage)."
            required
          />
        ) : (
          <>
            <TextField label="Bucket" size="small" fullWidth value={form.bucket} onChange={(e) => setField('bucket', e.target.value)} required />
            <TextField
              label="Region"
              size="small"
              fullWidth
              value={form.region}
              onChange={(e) => setField('region', e.target.value)}
              helperText="AWS region (e.g. us-east-1). MinIO usually accepts any string."
              required
            />
            <TextField
              label="Endpoint URL"
              size="small"
              fullWidth
              value={form.endpoint}
              onChange={(e) => setField('endpoint', e.target.value)}
              helperText="Optional. Leave empty for AWS. For MinIO: http://minio:9000."
            />
            <TextField label="Access key" size="small" fullWidth value={form.accessKey} onChange={(e) => setField('accessKey', e.target.value)} required />
            <TextField
              label="Secret key"
              size="small"
              type="password"
              fullWidth
              value={form.secretKey}
              onChange={(e) => setField('secretKey', e.target.value)}
              required={adding}
              helperText={
                adding
                  ? 'Stored encrypted at rest via the data-protection key ring.'
                  : 'Leave empty to keep the stored secret.'
              }
            />
            <TextField
              label="Key prefix"
              size="small"
              fullWidth
              value={form.prefix}
              onChange={(e) => setField('prefix', e.target.value)}
              helperText="Optional. Prepended to every object key (e.g. 'reeve')."
            />
            <FormControlLabel
              control={<Checkbox checked={form.forcePathStyle} onChange={(_, v) => setField('forcePathStyle', v)} />}
              label="Force path-style addressing (required for MinIO)"
            />
          </>
        )}
    </>
  )
}

interface ProviderRowContext {
  activeBackend: string
  isMigrationActive: boolean
  hostOperationsOn: boolean
  managed: boolean
  removePending: boolean
  onSwitch: (name: string) => void
  onEdit: (provider: ObjectStorageProvider) => void
  onRemove: (name: string) => void
}

function renderProviderRow(provider: ObjectStorageProvider, context: ProviderRowContext) {
  const { activeBackend, isMigrationActive, hostOperationsOn, managed, removePending } = context
  const active = provider.name === activeBackend
  return (
    <Paper
      key={provider.name}
      variant="outlined"
      sx={{ p: 1.5 }}
      data-testid={`provider-row-${provider.name}`}
    >
      <Stack
        direction={{ xs: 'column', md: 'row' }}
        spacing={1}
        sx={{ alignItems: { md: 'center' }, justifyContent: 'space-between' }}
      >
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <Typography sx={{ fontWeight: 600 }}>{provider.name}</Typography>
          <Chip label={provider.kind} size="small" />
          {active ? (
            <Chip label="active" color="primary" size="small" data-testid="active-backend-chip" />
          ) : null}
          {provider.kind === 's3' ? (
            <Chip
              label={provider.secretKeySet ? 'secret set' : 'no secret'}
              size="small"
              variant="outlined"
            />
          ) : null}
          <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
            {locationOf(provider)}
          </Typography>
        </Stack>
        <Stack direction="row" spacing={1}>
          <Button
            size="small"
            variant="contained"
            disabled={active || isMigrationActive || !hostOperationsOn}
            title={hostOperationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => context.onSwitch(provider.name)}
            aria-label={`Switch to ${provider.name}`}
          >
            Switch to
          </Button>
          {provider.origin !== 'builtIn' ? (
            <>
              <Button
                size="small"
                disabled={managed}
                onClick={() => context.onEdit(provider)}
                aria-label={`Edit ${provider.name}`}
              >
                Edit
              </Button>
              <Button
                size="small"
                color="error"
                disabled={managed || active || removePending}
                onClick={() => context.onRemove(provider.name)}
                aria-label={`Remove ${provider.name}`}
              >
                Remove
              </Button>
            </>
          ) : null}
        </Stack>
      </Stack>
    </Paper>
  )
}

function renderProvidersBody(
  backend: ObjectStorageBackendState,
  context: ProviderRowContext,
) {
  return (
    <Stack spacing={1} sx={{ mt: 1 }}>
      {backend.providers.map((provider) => renderProviderRow(provider, context))}
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        <Typography variant="body2" color="textSecondary">
          Health probe
        </Typography>
        {backend.health.ok ? (
          <Chip label="OK" color="success" size="small" />
        ) : (
          <Chip label="FAIL" color="error" size="small" />
        )}
        <Typography variant="caption">{backend.health.durationMs} ms</Typography>
      </Stack>
      {backend.health.error ? <Alert severity="warning">{backend.health.error}</Alert> : null}
    </Stack>
  )
}

function renderProvidersSection(
  isLoading: boolean,
  isError: boolean,
  backend: ObjectStorageBackendState | undefined,
  context: ProviderRowContext,
) {
  if (isLoading) return <CircularProgress size={24} />
  if (isError || !backend) return <Alert severity="error">Failed to load backend state.</Alert>
  return renderProvidersBody(backend, { ...context, activeBackend: backend.activeBackend })
}

interface MigrationBodyContext {
  isMigrationActive: boolean
  canPurge: boolean
  hostOperationsOn: boolean
  abortPending: boolean
  purgeMutation: {
    isPending: boolean
    isError: boolean
    isSuccess: boolean
    error: unknown
    data: { deletedObjects: number } | undefined
    mutate: () => void
  }
  onAbort: () => void
}

function renderMigrationProgress(migration: ObjectStorageMigrationState) {
  if (migration.totalObjects === null || migration.totalObjects <= 0) return null
  return (
    <Box>
      <LinearProgress
        variant="determinate"
        value={Math.round(((migration.copiedObjects ?? 0) * 100) / migration.totalObjects)}
      />
      <Typography variant="caption">
        {migration.copiedObjects ?? 0} / {pluralize(migration.totalObjects, 'object')}
      </Typography>
    </Box>
  )
}

function renderPurgeResult(purgeMutation: MigrationBodyContext['purgeMutation']) {
  return (
    <>
      {purgeMutation.isError ? (
        <Alert severity="error">
          {purgeMutation.error instanceof Error
            ? purgeMutation.error.message
            : String(purgeMutation.error)}
        </Alert>
      ) : null}
      {purgeMutation.isSuccess ? (
        <Alert severity="success">
          Purged {purgeMutation.data?.deletedObjects} objects from the old backend.
        </Alert>
      ) : null}
    </>
  )
}

function renderMigrationSection(
  isLoading: boolean,
  isError: boolean,
  migration: ObjectStorageMigrationState | undefined,
  context: MigrationBodyContext,
) {
  if (isLoading) return <CircularProgress size={24} />
  if (isError) return <Alert severity="error">Failed to load migration state.</Alert>
  if (migration?.status) return renderMigrationBody(migration, context)
  return (
    <Typography variant="body2" color="textSecondary">
      No migrations have been started.
    </Typography>
  )
}

function renderMigrationBody(
  migration: ObjectStorageMigrationState,
  context: MigrationBodyContext,
) {
  const { isMigrationActive, canPurge, hostOperationsOn, abortPending, purgeMutation } = context
  const error = migrationErrorOf(migration)
  return (
    <Stack spacing={2}>
      <Box>
        <Chip
          label={migration.status}
          color={migrationChipColor(migration.status)}
          size="small"
          data-testid="migration-status-chip"
        />
        <Typography variant="caption" sx={{ ml: 1 }}>
          {migration.sourceBackend} → {migration.targetBackend}
        </Typography>
      </Box>
      {renderMigrationProgress(migration)}
      {error ? <Alert severity="error">{error}</Alert> : null}
      {isMigrationActive ? (
        <Box>
          <Button
            variant="outlined"
            color="error"
            disabled={abortPending || !hostOperationsOn}
            title={hostOperationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={context.onAbort}
            data-testid="abort-migration-button"
          >
            Abort migration
          </Button>
        </Box>
      ) : null}
      {canPurge ? (
        <Button
          variant="outlined"
          color="warning"
          disabled={purgeMutation.isPending || !hostOperationsOn}
          title={hostOperationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          onClick={() => purgeMutation.mutate()}
          data-testid="purge-button"
        >
          {purgeMutation.isPending ? 'Purging…' : 'Purge old backend'}
        </Button>
      ) : null}
      {renderPurgeResult(purgeMutation)}
    </Stack>
  )
}

export function StoragePage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('home.manage')
  const managed = useIsFeatureManaged(featureKeys.objectStorage)
  const hostOperationsOn = useIsCapabilityOn('hostOperations')
  const queryClient = useQueryClient()

  const backendQuery = useQuery({
    queryKey: queryKeys.storage.backend,
    queryFn: ({ signal }) => apiClient.storage.getBackend(signal),
    enabled: canManage,
    refetchInterval: 10_000,
  })

  const migrationQuery = useQuery({
    queryKey: queryKeys.storage.migration,
    queryFn: ({ signal }) => apiClient.storage.getMigration(signal),
    enabled: canManage,
    refetchInterval: (query) => (isActiveMigrationStatus(query.state.data?.status) ? 1500 : 10_000),
  })

  const [dialog, setDialog] = useState<ProviderDialog | null>(null)
  const [form, setForm] = useState<ProviderForm>(emptyForm)
  const [dialogError, setDialogError] = useState<string | null>(null)
  const [switchTarget, setSwitchTarget] = useState<string | null>(null)
  const [migrateExisting, setMigrateExisting] = useState<boolean>(true)
  const [pageError, setPageError] = useState<string | null>(null)
  const [confirmAbort, setConfirmAbort] = useState(false)

  const refreshStorage = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.storage.migration })
    void queryClient.invalidateQueries({ queryKey: queryKeys.storage.backend })
  }

  const saveMutation = useMutation({
    mutationFn: (current: ProviderDialog) =>
      current.mode === 'add'
        ? apiClient.storage.addProvider(requestOf(form, true))
        : apiClient.storage.updateProvider(current.provider.name, requestOf(form, false)),
    onSuccess: () => {
      setDialog(null)
      setDialogError(null)
      refreshStorage()
    },
    onError: (err: unknown) => setDialogError(errorText(err)),
  })

  const removeMutation = useMutation({
    mutationFn: (name: string) => apiClient.storage.removeProvider(name),
    onSuccess: () => {
      setPageError(null)
      refreshStorage()
    },
    onError: (err: unknown) =>
      setPageError(isFeatureManagedCode((err as { errorCode?: string }).errorCode) ? null : errorText(err)),
  })

  const switchMutation = useMutation({
    mutationFn: (targetProvider: string) =>
      apiClient.storage.switchBackend({ targetProvider, migrateExistingData: migrateExisting }),
    onSuccess: () => {
      setSwitchTarget(null)
      setPageError(null)
      refreshStorage()
    },
    onError: (err: unknown) => {
      setSwitchTarget(null)
      setPageError(errorText(err))
    },
  })

  const abortMutation = useMutation({
    mutationFn: () => apiClient.storage.abortMigration(),
    onSuccess: () => {
      setConfirmAbort(false)
      setPageError(null)
      refreshStorage()
    },
    onError: (err: unknown) => {
      setConfirmAbort(false)
      setPageError(errorText(err))
      refreshStorage()
    },
  })

  const purgeMutation = useMutation({
    mutationFn: () => apiClient.storage.purgeOldBackend(),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.storage.backend })
    },
  })

  const wasManaged = useRef(managed)
  useEffect(() => {
    if (managed && !wasManaged.current) {
      setDialog(null)
      setDialogError(null)
      setPageError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.storage.backend })
      void queryClient.invalidateQueries({ queryKey: queryKeys.storage.migration })
    }
    wasManaged.current = managed
  }, [managed, queryClient])

  const openDialog = (next: ProviderDialog) => {
    setForm(next.mode === 'add' ? emptyForm : formOf(next.provider))
    setDialogError(null)
    setDialog(next)
  }

  const setField = <K extends keyof ProviderForm>(key: K, value: ProviderForm[K]) =>
    setForm((current) => ({ ...current, [key]: value }))

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error">You do not have permission to manage storage settings.</Alert>
      </Box>
    )
  }

  const backend = backendQuery.data
  const migration = migrationQuery.data
  const isMigrationActive = isActiveMigrationStatus(migration?.status)
  const canPurge =
    migration?.status === 'done' &&
    migration.sourceBackend !== null &&
    migration.sourceBackend !== migration.targetBackend
  const adding = dialog?.mode === 'add'
  const switchesToFolder =
    backend?.providers.find((provider) => provider.name === switchTarget)?.kind === 'filesystem'

  return (
    <Box sx={{ p: 3 }}>
      <PageHeader
        title="Object storage"
        subtitle="Where snapshots, exports and attachments live, the providers they can live in, and migration between them."
      />

      <Box role="status" aria-live="polite" sx={managed ? { mb: 2 } : undefined}>
        {managed ? <ManagedFeatureNotice /> : null}
      </Box>
      {hostOperationsOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

      {pageError ? (
        <Alert severity="error" sx={{ mt: 1 }} onClose={() => setPageError(null)}>
          {pageError}
        </Alert>
      ) : null}

      <Grid container spacing={3} sx={{ mt: 1 }}>
        <Grid size={{ xs: 12 }}>
          <Card>
            <CardContent>
              <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                <Typography variant="h6">Providers</Typography>
                <Button
                  variant="outlined"
                  size="small"
                  disabled={managed}
                  onClick={() => openDialog({ mode: 'add' })}
                  data-testid="add-provider-button"
                >
                  Add provider
                </Button>
              </Stack>
              <Typography variant="body2" color="textSecondary" gutterBottom>
                Switching the active provider triggers a copy-then-cutover migration. Writes are
                blocked during the migration; the old provider stays in place until you manually
                purge it.
              </Typography>
              {renderProvidersSection(backendQuery.isLoading, backendQuery.isError, backend, {
                activeBackend: backend?.activeBackend ?? '',
                isMigrationActive,
                hostOperationsOn,
                managed,
                removePending: removeMutation.isPending,
                onSwitch: setSwitchTarget,
                onEdit: (provider) => openDialog({ mode: 'edit', provider }),
                onRemove: (name) => removeMutation.mutate(name),
              })}
            </CardContent>
          </Card>
        </Grid>

        <Grid size={{ xs: 12 }}>
          <Paper sx={{ p: 2 }}>
            <Typography variant="h6" gutterBottom>
              Migration status
            </Typography>
            {renderMigrationSection(migrationQuery.isLoading, migrationQuery.isError, migration, {
              isMigrationActive,
              canPurge,
              hostOperationsOn,
              abortPending: abortMutation.isPending,
              purgeMutation,
              onAbort: () => setConfirmAbort(true),
            })}
          </Paper>
        </Grid>
      </Grid>

      <Dialog open={dialog !== null && !managed} onClose={() => setDialog(null)} fullWidth maxWidth="sm">
        <DialogTitle>{adding ? 'Add provider' : `Edit ${form.name}`}</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {renderProviderFormFields(form, adding, setField)}
            {dialogError ? <Alert severity="error">{dialogError}</Alert> : null}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDialog(null)}>Cancel</Button>
          <Button
            variant="contained"
            disabled={!dialog || !isFormComplete(form, adding) || saveMutation.isPending}
            onClick={() => dialog && saveMutation.mutate(dialog)}
          >
            {saveMutation.isPending ? 'Saving…' : 'Save'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={confirmAbort} onClose={() => setConfirmAbort(false)} fullWidth maxWidth="xs">
        <DialogTitle>Abort the migration?</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            The migration is marked failed and writes resume on the current provider, which stays
            active. Objects already copied stay in the target until a later migration to it clears
            them.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setConfirmAbort(false)}>Cancel</Button>
          <Button
            variant="contained"
            color="error"
            disabled={abortMutation.isPending}
            onClick={() => abortMutation.mutate()}
            data-testid="confirm-abort-migration-button"
          >
            {abortMutation.isPending ? 'Aborting…' : 'Abort migration'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={switchTarget !== null} onClose={() => setSwitchTarget(null)} fullWidth maxWidth="xs">
        <DialogTitle>Switch to {switchTarget}</DialogTitle>
        <DialogContent>
          <Typography variant="body2" gutterBottom>
            Objects are copied to the new provider and the active provider changes when the copy is
            verified.
          </Typography>
          <Alert severity="warning" sx={{ my: 1 }}>
            While files are copied, new files cannot be saved: plugin installs, repository syncs and
            plugins that store files get an error. Reading works.
          </Alert>
          {switchesToFolder ? (
            <Alert severity="info" sx={{ my: 1 }}>
              Every replica must see the same folder.
            </Alert>
          ) : null}
          <FormControlLabel
            control={
              <Switch
                checked={migrateExisting}
                onChange={(_, v) => setMigrateExisting(v)}
                data-testid="migrate-existing-switch"
              />
            }
            label="Copy existing objects to the new provider"
          />
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setSwitchTarget(null)}>Cancel</Button>
          <Button
            variant="contained"
            disabled={switchMutation.isPending}
            onClick={() => switchTarget && switchMutation.mutate(switchTarget)}
            data-testid="start-switch-button"
          >
            {switchMutation.isPending ? 'Starting…' : 'Start migration'}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
