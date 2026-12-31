import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { WorkloadParameterEditForm } from '../workloads/deployment/WorkloadParameterEditForm'
import { formValuesOf } from '../workloads/deployment/workloadParameters'
import { WorkloadConsentPanel } from '../workloads/wizard/WorkloadConsentPanel'
import { errorMessage } from '../workloads/deployment/deploymentErrors'
import { workloadQueryKeys } from '../workloads/queryKeys'
import { ApplicationWorkloadSettings, type ApplicationLabels } from '../applications/ApplicationParts'
import { manifestJsonOf } from '../applications/applicationQueries'
import { PLUGIN_POOL_WORKLOAD_ID } from './pluginPoolApplications'
import type {
  Application,
  ApplicationPreviewResponse,
  ApplicationType,
  PluginPoolsUpdatePreviewResponse,
  PluginPoolUpdatePreview,
} from '../../contracts/generated/applications'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

const REPLICAS_MIN = 1
const REPLICAS_MAX = 20
const REPLICAS_BOUNDS_TEXT = `The replica count is a whole number from ${REPLICAS_MIN} to ${REPLICAS_MAX}.`

function parseReplicas(text: string): number | null {
  if (!/^\d+$/.test(text.trim())) return null
  const value = Number(text)
  return value >= REPLICAS_MIN && value <= REPLICAS_MAX ? value : null
}

const ID_MAX_LENGTH = 256
const NAME_MAX_LENGTH = 200
const SETTINGS_FORM_ID = 'pool-deploy-settings'

function poolLabels(poolId: string): ApplicationLabels {
  return { subject: 'pool', testId: `pool-${poolId}`, formTestId: `pool-${poolId}` }
}

function useInvalidatePools() {
  const queryClient = useQueryClient()
  return () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPools })
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
    void queryClient.invalidateQueries({ queryKey: queryKeys.applications.all })
    void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
  }
}

interface Review {
  parameters: Record<string, string | null>
  preview: ApplicationPreviewResponse
}

interface PoolIdentity {
  id: string
  name: string
}

export function DeployPoolDialog({
  open,
  type,
  suggested,
  onClose,
  onDeployed,
}: {
  open: boolean
  type: ApplicationType | null
  suggested?: PoolIdentity
  onClose: () => void
  onDeployed: (pool: PluginPoolResponse) => void
}) {
  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth aria-labelledby="deploy-pool-title">
      <DialogTitle id="deploy-pool-title">Deploy a pool</DialogTitle>
      {open ? (
        type ? (
          <DeployPoolSteps type={type} suggested={suggested} onClose={onClose} onDeployed={onDeployed} />
        ) : (
          <>
            <DialogContent>
              <Alert severity="warning">This build of Reeve cannot deploy a plugin pool.</Alert>
            </DialogContent>
            <DialogActions>
              <Button onClick={onClose} variant="outlined">Close</Button>
            </DialogActions>
          </>
        )
      ) : null}
    </Dialog>
  )
}

function DeployPoolSteps({
  type,
  suggested,
  onClose,
  onDeployed,
}: {
  type: ApplicationType
  suggested?: PoolIdentity
  onClose: () => void
  onDeployed: (pool: PluginPoolResponse) => void
}) {
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const manifestJson = useMemo(() => manifestJsonOf(type.deploymentJson), [type.deploymentJson])
  const [id, setId] = useState(suggested?.id ?? '')
  const [name, setName] = useState(suggested?.name ?? '')
  const [replicasText, setReplicasText] = useState('1')
  const replicas = parseReplicas(replicasText)
  const [missingIdentity, setMissingIdentity] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const [chosen, setChosen] = useState<Record<string, string | null>>({})
  const [review, setReview] = useState<Review | null>(null)

  const baselineQuery = useQuery({
    queryKey: [...queryKeys.applications.types, type.typeId, type.version, 'baseline'],
    queryFn: () => apiClient.applications.preview(type.typeId, {}),
    retry: false,
    staleTime: 60_000,
  })
  const reservedParameters = useMemo(
    () => baselineQuery.data?.consent.workloads.flatMap((workload) => workload.reservedParameters) ?? [],
    [baselineQuery.data],
  )

  const previewMutation = useMutation({
    mutationFn: async (parameters: Record<string, string | null>) => ({
      parameters,
      preview: await apiClient.applications.preview(type.typeId, { parameters }),
    }),
    onSuccess: (result) => {
      setChosen(result.parameters)
      setReview(result)
    },
  })

  const deployMutation = useMutation({
    mutationFn: (accepted: Review) =>
      apiClient.pluginPools.deploy({
        id: id.trim(),
        name: name.trim(),
        replicas: replicas ?? 1,
        parameters: accepted.parameters,
        requirementsFingerprint: accepted.preview.requirementsFingerprint ?? '',
      }),
    onSuccess: onDeployed,
  })

  const currentValues = useMemo(() => formValuesOf(chosen), [chosen])

  const submitSettings = (parameters: Record<string, string | null>) => {
    if (id.trim() === '' || replicas === null) setAdvancedOpen(true)
    if (id.trim() === '' || name.trim() === '') {
      setMissingIdentity(true)
      return
    }
    if (replicas === null) return
    setMissingIdentity(false)
    previewMutation.mutate(parameters)
  }

  if (review === null) {
    const idField = (
      <TextField
        label="Pool id"
        size="small"
        fullWidth
        value={id}
        onChange={(e) => setId(e.target.value)}
        helperText="Lowercase letters, digits and hyphens, up to 63 characters, beginning and ending with a letter or digit."
        slotProps={{ htmlInput: { maxLength: ID_MAX_LENGTH, spellCheck: false, autoCapitalize: 'none' } }}
      />
    )
    const nameField = (
      <TextField
        label="Pool name"
        size="small"
        fullWidth
        value={name}
        onChange={(e) => setName(e.target.value)}
        slotProps={{ htmlInput: { maxLength: NAME_MAX_LENGTH } }}
      />
    )
    const settings = (
      <>
        <TextField
          label="Replicas"
          size="small"
          fullWidth
          type="number"
          value={replicasText}
          onChange={(e) => setReplicasText(e.target.value)}
          error={replicas === null}
          helperText={replicas === null ? REPLICAS_BOUNDS_TEXT : 'How many copies of the pool run.'}
          slotProps={{ htmlInput: { min: REPLICAS_MIN, max: REPLICAS_MAX, step: 1 } }}
        />
        {baselineQuery.isSuccess ? (
          <WorkloadParameterEditForm
            manifestJson={manifestJson}
            workloadId={PLUGIN_POOL_WORKLOAD_ID}
            currentValues={currentValues}
            canApprove
            onSubmit={submitSettings}
            submitting={previewMutation.isPending}
            testIdSuffix="pool-deploy"
            reservedParameters={reservedParameters}
            formId={SETTINGS_FORM_ID}
            showDescriptions
          />
        ) : null}
      </>
    )
    return (
      <>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography variant="body2" color="textSecondary">
              {suggested
                ? 'A plugin pool runs the plugins of this home. The suggested settings suit most homes: review what the pool needs, then deploy it.'
                : 'Reeve runs the pool through its workload provider, from the image of this build, and gives it its token. Choose its id, name and settings, then review what it needs.'}
            </Typography>
            {suggested ? null : idField}
            {nameField}
            {suggested ? (
              <Accordion
                disableGutters
                variant="outlined"
                expanded={advancedOpen}
                onChange={(_, expanded) => setAdvancedOpen(expanded)}
              >
                <AccordionSummary expandIcon={<ExpandMoreIcon />}>Advanced settings</AccordionSummary>
                <AccordionDetails>
                  <Stack spacing={2}>
                    {idField}
                    {settings}
                  </Stack>
                </AccordionDetails>
              </Accordion>
            ) : settings}
            {renderSettingsStatus({
              loading: baselineQuery.isLoading,
              baselineError: baselineQuery.error,
              onRetry: () => void baselineQuery.refetch(),
              missingIdentity,
              previewError: previewMutation.error,
            })}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose} variant="outlined" disabled={previewMutation.isPending}>
            Cancel
          </Button>
          <Button
            type="submit"
            form={SETTINGS_FORM_ID}
            variant="contained"
            disabled={!baselineQuery.isSuccess || previewMutation.isPending}
          >
            Review deployment
          </Button>
        </DialogActions>
      </>
    )
  }

  return renderPoolReview({
    poolId: id.trim(),
    review,
    canApprove,
    privilegedInstallOn,
    deployError: deployMutation.error,
    deploying: deployMutation.isPending,
    onBack: () => {
      deployMutation.reset()
      setReview(null)
    },
    onDeploy: () => deployMutation.mutate(review),
  })
}

interface SettingsStatusProps {
  loading: boolean
  baselineError: unknown
  onRetry: () => void
  missingIdentity: boolean
  previewError: unknown
}

function renderSettingsStatus({ loading, baselineError, onRetry, missingIdentity, previewError }: SettingsStatusProps) {
  return (
    <>
      {loading ? <CircularProgress size={24} /> : null}
      {baselineError ? (
        <Alert
          severity="error"
          role="alert"
          action={
            <Button color="inherit" size="small" onClick={onRetry}>
              Retry
            </Button>
          }
        >
          {errorMessage(baselineError, 'What a pool needs could not be read.')}
        </Alert>
      ) : null}
      {missingIdentity ? (
        <Alert severity="error" role="alert">
          The pool needs an id and a name.
        </Alert>
      ) : null}
      {previewError ? (
        <Alert severity="error" role="alert">
          {errorMessage(previewError, 'The deployment could not be reviewed.')}
        </Alert>
      ) : null}
    </>
  )
}

interface PoolReviewProps {
  poolId: string
  review: Review
  canApprove: boolean
  privilegedInstallOn: boolean
  deployError: unknown
  deploying: boolean
  onBack: () => void
  onDeploy: () => void
}

function renderPoolReview(props: PoolReviewProps) {
  const { poolId, review, canApprove, privilegedInstallOn, deployError, deploying, onBack, onDeploy } = props
  const { preview } = review
  const privilegedBlocked = preview.requiresPrivilegedInstall && !privilegedInstallOn
  const deployable = preview.consent.ok && preview.requirementsFingerprint !== null

  return (
    <>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }} data-testid="pool-deploy-review">
          <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
            Review what the pool {poolId} needs
          </Typography>
          {deployable ? (
            <WorkloadConsentPanel preview={preview.consent} userHasApprove={canApprove} />
          ) : (
            <Alert severity="error" role="alert">
              {preview.consent.error ?? 'The deployment cannot be reviewed with these settings.'}
            </Alert>
          )}
          {deployable && privilegedBlocked ? (
            <Stack spacing={1}>
              <Typography variant="body2">
                The pool needs more than the baseline, which the <code>privileged-install</code> switch allows.
              </Typography>
              <CapabilitySwitchedOffNotice />
            </Stack>
          ) : null}
          {deployError ? (
            <Alert severity="error" role="alert" data-testid="pool-deploy-error">
              {errorMessage(deployError, 'The pool could not be deployed.')}
            </Alert>
          ) : null}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button
          onClick={onBack}
          disabled={deploying}
        >
          Back
        </Button>
        <Button
          variant="contained"
          onClick={onDeploy}
          disabled={!deployable || !canApprove || privilegedBlocked || deploying}
          data-testid="pool-deploy"
        >
          {deploying ? 'Deploying…' : 'Deploy the pool'}
        </Button>
      </DialogActions>
    </>
  )
}

export function PoolReplicasDialog({ pool, onClose }: { pool: PluginPoolResponse; onClose: () => void }) {
  const invalidate = useInvalidatePools()
  const [text, setText] = useState(String(pool.replicas))
  const replicas = parseReplicas(text)

  const mutation = useMutation({
    mutationFn: (count: number) => apiClient.pluginPools.change(pool.id, { replicas: count }),
    onSuccess: () => {
      invalidate()
      onClose()
    },
  })

  return (
    <Dialog open onClose={mutation.isPending ? undefined : onClose} maxWidth="xs" fullWidth aria-labelledby="pool-replicas-title">
      <DialogTitle id="pool-replicas-title">Replicas of {pool.name}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <TextField
            label="Replicas"
            size="small"
            fullWidth
            type="number"
            value={text}
            onChange={(e) => setText(e.target.value)}
            error={replicas === null}
            helperText={replicas === null ? REPLICAS_BOUNDS_TEXT : undefined}
            slotProps={{ htmlInput: { min: REPLICAS_MIN, max: REPLICAS_MAX, step: 1 } }}
          />
          {mutation.error ? (
            <Alert severity="error" role="alert">
              {errorMessage(mutation.error, 'The replica count could not be changed.')}
            </Alert>
          ) : null}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} variant="outlined" disabled={mutation.isPending}>Cancel</Button>
        <Button
          variant="contained"
          disabled={replicas === null || mutation.isPending}
          onClick={() => { if (replicas !== null) mutation.mutate(replicas) }}
        >
          Save
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function stopMessage(pool: PluginPoolResponse): string {
  const plugins = (pool.types ?? []).map((type) => type.displayName ?? type.pluginTypeId)
  return plugins.length === 0
    ? `Stop the pool ${pool.name}? No plugin runs in it.`
    : `Stop the pool ${pool.name}? These plugins stop with it, and their devices do not answer until you start the pool again: ${plugins.join(', ')}.`
}

function PoolStartStopButton({
  poolName,
  running,
  busy,
  onClick,
}: {
  poolName: string
  running: boolean
  busy: boolean
  onClick: () => void
}) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const action = running ? 'Stop' : 'Start'
  return (
    <Button
      size="small"
      variant="outlined"
      onClick={onClick}
      disabled={!pluginInstallOn || busy}
      title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
      aria-label={`${action} ${poolName}`}
    >
      {action}
    </Button>
  )
}

function PoolActions({
  poolName,
  running,
  busy,
  onStart,
  onStop,
  hasSettings,
  settingsShown,
  onToggleSettings,
}: {
  poolName: string
  running: boolean
  busy: boolean
  onStart: () => void
  onStop: () => void
  hasSettings: boolean
  settingsShown: boolean
  onToggleSettings: () => void
}) {
  return (
    <>
      <PoolStartStopButton poolName={poolName} running={running} busy={busy} onClick={running ? onStop : onStart} />
      {hasSettings ? (
        <Button
          size="small"
          onClick={onToggleSettings}
          aria-expanded={settingsShown}
          aria-label={`Settings of ${poolName}`}
        >
          {settingsShown ? 'Hide settings' : 'Settings'}
        </Button>
      ) : null}
    </>
  )
}

export function PoolApplicationSection({
  pool,
  application,
  applicationsLoaded,
  canManage,
}: {
  pool: PluginPoolResponse
  application: Application | null
  applicationsLoaded: boolean
  canManage: boolean
}) {
  const invalidate = useInvalidatePools()
  const [showSettings, setShowSettings] = useState(false)
  const [confirmingStop, setConfirmingStop] = useState(false)
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const labels = poolLabels(pool.id)
  const manifestJson = useMemo(() => manifestJsonOf(application?.deploymentJson), [application?.deploymentJson])

  const enabledMutation = useMutation({
    mutationFn: (target: Application) => apiClient.applications.setEnabled(target.id, !target.enabled),
    onSuccess: invalidate,
    onSettled: () => setConfirmingStop(false),
  })

  if (pool.applicationId === null) {
    return (
      <Alert severity="warning" sx={{ mt: 2 }} data-testid={`pool-${pool.id}-not-deployed`}>
        Reeve did not deploy this pool, so it cannot connect. Deploy a pool, move these types there and delete this
        one.
      </Alert>
    )
  }

  if (application === null) {
    return applicationsLoaded ? (
      <Alert severity="warning" sx={{ mt: 2 }} data-testid={`pool-${pool.id}-application-missing`}>
        The deployment of this pool is gone, so it cannot connect. Deploy a pool, move these types there and delete
        this one.
      </Alert>
    ) : null
  }

  const updating = application.updateIntentId !== null
  const workload = application.workloads.find((candidate) => candidate.workloadId === PLUGIN_POOL_WORKLOAD_ID)

  return (
    <Stack spacing={1.5} sx={{ mt: 2 }} data-testid={`pool-${pool.id}-application`}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
        <Chip
          size="small"
          label={application.enabled ? 'Running' : 'Stopped'}
          color={application.enabled ? 'success' : 'default'}
        />
        {application.workloads.map((candidate) => (
          <Chip key={candidate.workloadInstanceId} size="small" variant="outlined" label={candidate.state} />
        ))}
        <Typography variant="body2" color="textSecondary">
          {application.version ? `Version ${application.version}` : 'Reeve has no record of the version it runs.'}
        </Typography>
        {canManage ? (
          <PoolActions
            poolName={pool.name}
            running={application.enabled}
            busy={enabledMutation.isPending || updating}
            onStart={() => enabledMutation.mutate(application)}
            onStop={() => setConfirmingStop(true)}
            hasSettings={workload !== undefined}
            settingsShown={showSettings}
            onToggleSettings={() => setShowSettings((shown) => !shown)}
          />
        ) : null}
      </Stack>
      <ConfirmDialog
        open={confirmingStop}
        title="Stop pool"
        message={stopMessage(pool)}
        confirmLabel="Stop"
        busy={enabledMutation.isPending}
        onConfirm={() => enabledMutation.mutate(application)}
        onCancel={() => setConfirmingStop(false)}
      />
      {enabledMutation.error ? (
        <Alert severity="error" role="alert">
          {errorMessage(enabledMutation.error, 'The pool could not be started or stopped.')}
        </Alert>
      ) : null}
      {showSettings && workload ? (
        <>
          <Divider />
          {operationsOn ? null : <CapabilitySwitchedOffNotice />}
          <ApplicationWorkloadSettings
            workload={workload}
            manifestJson={manifestJson}
            labels={labels}
            onChanged={invalidate}
            showDescriptions
          />
        </>
      ) : null}
    </Stack>
  )
}

function poolTitle(pool: PluginPoolUpdatePreview): string {
  return pool.poolName ?? pool.poolId ?? pool.applicationId
}

function poolUpdatable(pool: PluginPoolUpdatePreview): boolean {
  return pool.enabled && pool.consent.ok && pool.requirementsFingerprint !== null
}

export function PoolsUpdateSection({ applications }: { applications: Application[] }) {
  const [reviewed, setReviewed] = useState<PluginPoolsUpdatePreviewResponse | null>(null)
  const updatingTo = applications.find((candidate) => candidate.updateIntentId !== null)
  const previewQuery = useQuery({
    queryKey: queryKeys.pluginPoolsUpdate,
    queryFn: ({ signal }) => apiClient.pluginPools.updatePreview(signal),
    enabled: applications.length > 0 && !updatingTo,
    retry: false,
    refetchInterval: 30_000,
  })
  const preview = previewQuery.data
  const reviewable = applications.length > 0 && !updatingTo && !previewQuery.error && preview != null && !preview.automatic
  if (!reviewable && reviewed !== null) {
    setReviewed(null)
  }

  if (applications.length === 0) {
    return null
  }

  if (updatingTo) {
    return (
      <Alert severity="info" sx={{ my: 2 }} data-testid="pools-updating">
        {updatingTo.availableVersion
          ? `The pools are being updated to version ${updatingTo.availableVersion}.`
          : 'The pools are being updated.'}
      </Alert>
    )
  }

  if (previewQuery.error) {
    return (
      <Alert severity="warning" sx={{ my: 2 }} data-testid="pools-update-unavailable">
        {errorMessage(previewQuery.error, "The pools' update could not be read.")}
      </Alert>
    )
  }

  if (!preview) {
    return null
  }

  if (preview.automatic) {
    return (
      <Alert severity="info" sx={{ my: 2 }} data-testid="pools-update-automatic">
        Reeve updates the pools to version {preview.toVersion} on its own.
      </Alert>
    )
  }

  return (
    <>
      <Alert
        severity="info"
        sx={{ my: 2 }}
        data-testid="pools-update-available"
        action={
          <Button color="inherit" size="small" onClick={() => setReviewed(preview)} data-testid="pools-review-update">
            Review the pools&apos; update
          </Button>
        }
      >
        This build of Reeve has version {preview.toVersion} of the pools, and they run {preview.fromVersion}.{' '}
        {updateWaitReason(preview)} They keep running {preview.fromVersion} until it is reviewed.
      </Alert>
      {reviewed && <PoolsUpdateDialog open preview={reviewed} onClose={() => setReviewed(null)} />}
    </>
  )
}

function updateWaitReason(preview: PluginPoolsUpdatePreviewResponse): string {
  if (preview.pools.some((pool) => pool.lastUpdateFailed)) {
    return 'Their last update to it did not complete, so Reeve does not start it again on its own.'
  }
  if (preview.pools.some((pool) => !pool.enabled)) {
    return 'A pool is stopped, so Reeve does not update them on its own.'
  }
  return 'The update needs more than the pools were allowed.'
}

function PoolsUpdateDialog({
  open,
  preview,
  onClose,
}: {
  open: boolean
  preview: PluginPoolsUpdatePreviewResponse
  onClose: () => void
}) {
  const invalidate = useInvalidatePools()
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const privilegedBlocked = preview.pools.some((pool) => pool.requiresPrivilegedInstall) && !privilegedInstallOn
  const updatable = preview.pools.every(poolUpdatable)

  const updateMutation = useMutation({
    mutationFn: () =>
      apiClient.pluginPools.update({
        pools: preview.pools.map((pool) => ({
          applicationId: pool.applicationId,
          requirementsFingerprint: pool.requirementsFingerprint ?? '',
        })),
      }),
    onSuccess: () => {
      invalidate()
      onClose()
    },
  })

  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth aria-labelledby="pools-update-title">
      <DialogTitle id="pools-update-title">Review the pools&apos; update</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }} data-testid="pools-update-review">
          <Typography variant="body2">
            Every pool moves from version {preview.fromVersion} to {preview.toVersion} together.
          </Typography>
          {preview.pools.map((pool) => (
            <Stack key={pool.applicationId} spacing={1} data-testid={`pools-update-pool-${pool.poolId ?? pool.applicationId}`}>
              <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                {poolTitle(pool)}
              </Typography>
              {!pool.enabled ? (
                <Alert severity="warning">Start the pool {poolTitle(pool)} to update the pools.</Alert>
              ) : null}
              {pool.consent.ok && pool.requirementsFingerprint !== null ? (
                <WorkloadConsentPanel preview={pool.consent} userHasApprove={canApprove} />
              ) : (
                <Alert severity="error" role="alert">
                  {pool.consent.error ?? 'The update of this pool cannot be reviewed.'}
                </Alert>
              )}
            </Stack>
          ))}
          {privilegedBlocked ? (
            <Stack spacing={1} data-testid="pools-update-privileged">
              <Typography variant="body2">
                The update needs more than the baseline, which the <code>privileged-install</code> switch allows.
              </Typography>
              <CapabilitySwitchedOffNotice />
            </Stack>
          ) : pluginInstallOn ? null : (
            <CapabilitySwitchedOffNotice />
          )}
          {updateMutation.error ? (
            <Alert severity="error" role="alert" data-testid="pools-update-error">
              {errorMessage(updateMutation.error, 'The pools could not be updated.')}
            </Alert>
          ) : null}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} variant="outlined" disabled={updateMutation.isPending}>
          Cancel
        </Button>
        <Button
          variant="contained"
          onClick={() => updateMutation.mutate()}
          disabled={!pluginInstallOn || !canApprove || privilegedBlocked || !updatable || updateMutation.isPending}
          title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          data-testid="pools-update"
        >
          {updateMutation.isPending ? 'Updating…' : 'Update the pools'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
