import { useCallback, useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Collapse from '@mui/material/Collapse'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControlLabel from '@mui/material/FormControlLabel'
import LinearProgress from '@mui/material/LinearProgress'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Step from '@mui/material/Step'
import StepLabel from '@mui/material/StepLabel'
import Stepper from '@mui/material/Stepper'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import {
  type CreatePluginInstanceRequest,
  type InstallPluginFromRepositoryRequest,
  type PluginUpdateAnomaly,
  pluginUpdateAnomalySchema,
} from '../../contracts/generated/plugins'
import {
  manifestRequestedDeviceTypes,
  manifestRequestedHosts,
  manifestRequestedPermissions,
  type PluginManifest,
} from '../../contracts/pluginRepositoryContracts'
import { PluginInstallAnomalyModal } from './PluginInstallAnomalyModal'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import { PluginUpdateConsentDiff } from './PluginUpdateConsentDiff'
import { PluginConfigFields } from './PluginConfigFields'
import { configHostFieldErrors, invalidConfigFieldsOf, serverRefusedFields } from './pluginConfigHosts'
import { usePluginConfigFields } from './usePluginConfigFields'
import { getInitialConfig } from './pluginConfigInitial'
import { computeUpdatePrefillParameters, computeUpdatePrefillProvider } from './pluginUpdatePrefill'
import { useUpdateDiff } from './useUpdateDiff'
import { adoptableWorkloads } from './resourceAdoption'
import { UpdateIdentityHeader } from './UpdateIdentityHeader'
import { SourceSwitchNotice } from './SourceSwitchNotice'
import {
  manifestConfigSchema,
  resolveInstallIdentity,
  type PluginInstallDialogProps,
} from './pluginInstallShared'
import { useAuthStore } from '../auth/authStore'
import {
  buildWorkloadInstallRequest,
  networkChoiceInvalidatesConsent,
  readNetworkConsentChoice,
  sameNetworkChoice,
  type NetworkConsentChoice,
  type WizardStepValidity,
  type WorkloadWizardState,
  type WorkloadProviderName,
  type WorkloadWizardStepId,
  type WorkloadWizardTarget,
} from '../workloads/wizard/wizardTypes'
import { workloadQueryKeys } from '../workloads/queryKeys'
import { WorkloadConsentStep } from '../workloads/wizard/WorkloadConsentStep'
import { WorkloadProviderStep } from '../workloads/wizard/WorkloadProviderStep'
import { WorkloadPrerequisitesStep } from '../workloads/wizard/WorkloadPrerequisitesStep'
import { WorkloadParametersStep } from '../workloads/wizard/WorkloadParametersStep'
import { WorkloadResourcesUpdateStep } from '../workloads/update/WorkloadResourcesUpdateStep'
import {
  WorkloadDeployStep,
  type WorkloadDeployInstallState,
} from '../workloads/wizard/WorkloadDeployStep'

const STEP_LABELS: Record<WorkloadWizardStepId, string> = {
  consent: 'Consent',
  provider: 'Provider',
  prerequisites: 'Prerequisites',
  parameters: 'Parameters',
  resources: 'Resources',
  deploy: 'Deploy',
}

const PARAMETER_DEPENDENT_STEPS: ReadonlySet<WorkloadWizardStepId> = new Set(['parameters', 'prerequisites', 'deploy'])

const INSTANCE_WARNING_ANCHOR = { vertical: 'top', horizontal: 'center' } as const

export function WorkloadInstallWizard({
  open,
  seedKey,
  repositoryId,
  version,
  title,
  onClose,
  onInstalled,
  manifest,
  updateForInstanceId,
  updateForInstanceName,
  updateForInstanceEnabled,
  currentVersion,
  alreadyInstalled = false,
  sourceSwitchFrom = null,
}: PluginInstallDialogProps & { manifest: PluginManifest | null }) {
  const userPermissions = useAuthStore((s) => s.user)?.permissions ?? []
  const wizardQueryClient = useQueryClient()

  const requested = useMemo(() => manifestRequestedPermissions(manifest), [manifest])
  const requestedTypes = useMemo(() => manifestRequestedDeviceTypes(manifest), [manifest])
  const requestedHosts = useMemo(() => manifestRequestedHosts(manifest), [manifest])
  const configFields = useMemo(() => manifestConfigSchema(manifest), [manifest])
  const labelFields = usePluginConfigFields(manifest?.pluginTypeId, manifest, requestedHosts)

  const target: WorkloadWizardTarget = useMemo(
    () => ({
      repositoryId,
      version: version ?? '',
      seedKey,
      moduleId: manifest?.pluginTypeId ?? '',
      manifestJson: manifest ? JSON.stringify(manifest) : null,
    }),
    [repositoryId, version, seedKey, manifest],
  )

  const isUpdate = !!updateForInstanceId
  const createsFirstInstance = !isUpdate && !alreadyInstalled
  const currentWorkloadsQuery = useQuery({
    queryKey: workloadQueryKeys.list(updateForInstanceId ?? ''),
    queryFn: ({ signal }) => apiClient.workloads.list(updateForInstanceId!, signal),
    enabled: open && isUpdate,
    staleTime: 60_000,
  })

  const prefillParameters = useMemo<Record<string, string | null> | null>(() => {
    if (!isUpdate) return null
    const data = currentWorkloadsQuery.data
    if (!data) return null
    return computeUpdatePrefillParameters(manifest, data.instances)
  }, [isUpdate, currentWorkloadsQuery.data, manifest])

  const prefillProvider = useMemo<WorkloadProviderName | null>(() => {
    if (!isUpdate) return null
    const data = currentWorkloadsQuery.data
    if (!data) return null
    return computeUpdatePrefillProvider(data.instances)
  }, [isUpdate, currentWorkloadsQuery.data])

  const { steps, asks: updateAsks, cleanUpdate, consentPreview, diffPending } = useUpdateDiff({
    open,
    isUpdate,
    updateForInstanceId: updateForInstanceId ?? undefined,
    pluginTypeId: manifest?.pluginTypeId ?? undefined,
    version,
    currentVersion,
    requested,
    requestedTypes,
    requestedHosts,
  })

  const adoptableResourceWorkloads = useMemo(
    () => adoptableWorkloads(consentPreview?.workloads ?? []),
    [consentPreview],
  )
  const [adoptedResourceWorkloadIds, setAdoptedResourceWorkloadIds] = useState<string[]>([])
  const toggleResourceAdoption = useCallback((workloadId: string) => {
    setAdoptedResourceWorkloadIds((prev) =>
      prev.includes(workloadId) ? prev.filter((id) => id !== workloadId) : [...prev, workloadId],
    )
  }, [])

  const [activeIndex, setActiveIndex] = useState(0)
  const [wizardState, setWizardState] = useState<WorkloadWizardState>({
    deploymentConsentAcknowledged: false,
    provider: null,
    parameters: {},
    retainedRestore: {},
  })
  const [stepValidity, setStepValidity] = useState<WizardStepValidity>({ canAdvance: false })
  const [ackedNetworkChoice, setAckedNetworkChoice] = useState<NetworkConsentChoice | null>(null)
  const [postureEditWithdrewConsent, setPostureEditWithdrewConsent] = useState(false)

  const [displayName, setDisplayName] = useState('')
  const [isEnabled, setIsEnabled] = useState(true)
  const [grantedCodes, setGrantedCodes] = useState<string[]>([])
  const [grantedTypes, setGrantedTypes] = useState<string[]>([])
  const [grantedHosts, setGrantedHosts] = useState<string[]>([])
  const [config, setConfig] = useState<Record<string, string>>({})
  const [configDirty, setConfigDirty] = useState(false)
  const [revealConfigErrors, setRevealConfigErrors] = useState(false)

  const [pendingAnomalies, setPendingAnomalies] = useState<PluginUpdateAnomaly[] | null>(null)
  const [restartSnackbarOpen, setRestartSnackbarOpen] = useState(false)
  const [hostUpgradeReason, setHostUpgradeReason] = useState<string | null>(null)
  const [artifactRejectedReason, setArtifactRejectedReason] = useState<string | null>(null)
  const [showUpdateParameters, setShowUpdateParameters] = useState(false)
  const [installedInstanceId, setInstalledInstanceId] = useState<string | null>(null)
  const [installCommitted, setInstallCommitted] = useState(false)
  const [instanceFailureReason, setInstanceFailureReason] = useState<string | null>(null)

  const [seededKey, setSeededKey] = useState<string | null>(null)
  const [paramPrefillKey, setParamPrefillKey] = useState<string | null>(null)
  if (open && seedKey !== seededKey) {
    setSeededKey(seedKey)
    setActiveIndex(0)
    setWizardState({
      deploymentConsentAcknowledged: false,
      provider: null,
      parameters: {},
      retainedRestore: {},
    })
    setStepValidity({ canAdvance: false })
    setGrantedCodes(requested.map((r) => r.code))
    setGrantedTypes(requestedTypes)
    setGrantedHosts(requestedHosts)
    setConfig(getInitialConfig(configFields))
    setConfigDirty(false)
    setRevealConfigErrors(false)
    setInstalledInstanceId(null)
    setInstallCommitted(false)
    setInstanceFailureReason(null)
    setShowUpdateParameters(false)
    setPostureEditWithdrewConsent(false)
    setAdoptedResourceWorkloadIds([])
  }
  if (!open && seededKey !== null) {
    setSeededKey(null)
    setDisplayName('')
    setIsEnabled(true)
    setConfigDirty(false)
    setPendingAnomalies(null)
    setInstalledInstanceId(null)
    setInstallCommitted(false)
    setInstanceFailureReason(null)
    setParamPrefillKey(null)
    setShowUpdateParameters(false)
    setPostureEditWithdrewConsent(false)
    setAdoptedResourceWorkloadIds([])
  }

  const patch = (partial: Partial<WorkloadWizardState>) =>
    setWizardState((current) => ({ ...current, ...partial }))

  if (open) {
    const currentNetworkChoice = readNetworkConsentChoice(wizardState.parameters)
    if (ackedNetworkChoice === null) {
      setAckedNetworkChoice(currentNetworkChoice)
    } else if (!sameNetworkChoice(ackedNetworkChoice, currentNetworkChoice)) {
      setAckedNetworkChoice(currentNetworkChoice)
      if (networkChoiceInvalidatesConsent(ackedNetworkChoice, currentNetworkChoice)) {
        setPostureEditWithdrewConsent(true)
        setWizardState((current) => ({
          ...current,
          deploymentConsentAcknowledged: false,
        }))
      }
    }
  }
  if (!open && ackedNetworkChoice !== null) setAckedNetworkChoice(null)

  if (open && isUpdate && prefillParameters !== null && paramPrefillKey !== seedKey) {
    setParamPrefillKey(seedKey)
    setWizardState((current) => {
      const nextParameters = { ...current.parameters }
      for (const [key, value] of Object.entries(prefillParameters)) {
        const existing = nextParameters[key]
        if (existing === undefined || existing === null || existing === '') {
          nextParameters[key] = value
        }
      }
      const nextProvider = current.provider ?? prefillProvider
      return { ...current, provider: nextProvider, parameters: nextParameters }
    })
  }

  const consentInherited = cleanUpdate && !postureEditWithdrewConsent

  function installIdentity() {
    return resolveInstallIdentity({
      isUpdate,
      updateForInstanceName,
      updateForInstanceEnabled,
      displayName,
      isEnabled,
      manifest,
      version: version!,
      configFieldCount: configFields.length,
      configDirty,
      alreadyInstalled,
    })
  }

  function buildReq(acknowledgedAnomalies?: string[]): InstallPluginFromRepositoryRequest {
    const identity = installIdentity()

    const request = buildWorkloadInstallRequest({
      version: version!,
      identity,
      config,
      grantedPermissions: grantedCodes,
      grantedDeviceTypes: grantedTypes,
      grantedHosts,
      consentInherited,
      state: wizardState,
      acknowledgedAnomalies,
      adoptDeclaredResourceWorkloadIds: adoptedResourceWorkloadIds.filter((id) =>
        adoptableResourceWorkloads.some((w) => w.workloadId === id)),
    })
    return isUpdate && updateForInstanceId ? { ...request, instanceId: updateForInstanceId } : request
  }

  function isCurrentRun(runSeedKey: string | null): boolean {
    return open && runSeedKey === seedKey
  }

  const createInstanceMutation = useMutation({
    mutationFn: (run: { seedKey: string | null; payload: CreatePluginInstanceRequest }) =>
      apiClient.plugins.createInstance(run.payload),
    onSuccess: (instance, run) => {
      if (!isCurrentRun(run.seedKey)) return
      void wizardQueryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void wizardQueryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
      setInstalledInstanceId(instance.id)
    },
    onError: (error: unknown) => {
      setInstanceFailureReason(error instanceof Error ? error.message : 'The server rejected it.')
    },
  })

  const installMutation = useMutation({
    mutationFn: (run: { seedKey: string | null; request: InstallPluginFromRepositoryRequest }) =>
      apiClient.pluginRepositories.install(repositoryId, run.request),
    onSuccess: (data, run) => {
      if (!isCurrentRun(run.seedKey)) return
      void wizardQueryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void wizardQueryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      onInstalled?.(data)
      setInstallCommitted(true)
      if (data.hostUpgradeReason) setHostUpgradeReason(data.hostUpgradeReason)
      else if (data.artifactRejectedReason) setArtifactRejectedReason(data.artifactRejectedReason)
      else if (data.requiresRestart) setRestartSnackbarOpen(true)
      if (isUpdate) {
        setInstalledInstanceId(updateForInstanceId!)
        return
      }
      if (!createsFirstInstance) return
      createInstanceMutation.mutate({
        seedKey: run.seedKey,
        payload: {
          pluginTypeId: data.pluginTypeId,
          displayName: run.request.displayName,
          isEnabled: run.request.isEnabled ?? false,
          config,
          ...(run.request.deploymentParameters
            ? { deploymentParameters: run.request.deploymentParameters }
            : {}),
        },
      })
    },
    onError: (error: unknown) => {
      if (
        error instanceof ApiError &&
        error.status === 409 &&
        error.data !== null &&
        typeof error.data === 'object'
      ) {
        const body = error.data as Record<string, unknown>
        if (body.reason === 'requires_confirmation' && Array.isArray(body.anomalies)) {
          const parsed = body.anomalies
            .map((item: unknown) => pluginUpdateAnomalySchema.safeParse(item))
            .filter((r): r is { success: true; data: PluginUpdateAnomaly } => r.success)
            .map((r) => r.data)
          setPendingAnomalies(parsed)
          return
        }
      }
      if (invalidConfigFieldsOf(error).length > 0) {
        const parametersIndex = steps.indexOf('parameters')
        if (parametersIndex >= 0) setActiveIndex(parametersIndex)
        else setShowUpdateParameters(true)
      }
    },
  })

  function deploy(acknowledgedAnomalies?: string[]) {
    if (!version || holdForConfigErrors()) return
    setInstanceFailureReason(null)
    installMutation.mutate({ seedKey, request: buildReq(acknowledgedAnomalies) })
  }

  function retryDeploy() {
    if (!version) return
    installMutation.reset()
    setInstanceFailureReason(null)
    installMutation.mutate({ seedKey, request: buildReq() })
  }

  const activeStepIndex = Math.min(activeIndex, steps.length - 1)
  const activeStepId = steps[activeStepIndex]
  const isLast = activeStepIndex === steps.length - 1

  const updateParamsPending = isUpdate && currentWorkloadsQuery.data === undefined
  const updateParamsGated = updateParamsPending && PARAMETER_DEPENDENT_STEPS.has(activeStepId)
  const deployBusy = installMutation.isPending || createInstanceMutation.isPending
  const sendsConfig = installIdentity().includeConfig || createsFirstInstance
  const configHostInvalid = sendsConfig && Object.keys(configHostFieldErrors(requestedHosts, config)).length > 0
  const canAdvance = stepValidity.canAdvance && !updateParamsGated && !diffPending && !deployBusy

  function holdForConfigErrors(): boolean {
    if (!configHostInvalid) return false
    setRevealConfigErrors(true)
    setShowUpdateParameters(true)
    return true
  }

  function handleNext() {
    if (activeStepId === 'parameters' && holdForConfigErrors()) return
    setActiveIndex(Math.min(steps.length - 1, activeStepIndex + 1))
  }

  const serverInvalidFields = serverRefusedFields(installMutation.error, installMutation.variables?.request.config, config)

  const installErrorMessage =
    installMutation.error instanceof Error && pendingAnomalies === null &&
    !(
      installMutation.error instanceof ApiError &&
      installMutation.error.status === 409 &&
      installMutation.error.data !== null &&
      typeof installMutation.error.data === 'object' &&
      (installMutation.error.data as Record<string, unknown>).reason === 'requires_confirmation'
    )
      ? installMutation.error.message
      : null

  const deployWithoutInstance = installCommitted && !isUpdate && !createsFirstInstance

  const deployInstallState: WorkloadDeployInstallState = {
    phase: installedInstanceId || deployWithoutInstance
      ? 'installed'
      : deployBusy
        ? 'pending'
        : installErrorMessage
          ? 'error'
          : 'idle',
    moduleInstanceId: installedInstanceId,
    errorMessage: installErrorMessage,
  }

  const stepProps = {
    target,
    state: wizardState,
    patch,
    onValidityChange: setStepValidity,
    userPermissions,
  }

  function renderUpdateParamsGate() {
    return (
      <Stack spacing={2} data-testid="update-params-loading">
        {currentWorkloadsQuery.isError ? (
          <Alert
            severity="error"
            data-testid="update-params-error"
            action={
              <Button color="inherit" size="small" onClick={() => void currentWorkloadsQuery.refetch()}>
                Retry
              </Button>
            }
          >
            Couldn’t load this deployment’s current parameters — updating now could blank the running
            configuration. Retry, or cancel and try again.
          </Alert>
        ) : (
          <Typography variant="body2" color="textSecondary">
            Loading the current configuration…
          </Typography>
        )}
      </Stack>
    )
  }

  function renderUpdateDiffGate() {
    return (
      <Stack spacing={2} sx={{ py: 3 }} data-testid="update-diff-loading">
        <Typography variant="body2" color="textSecondary">
          Checking what this update changes…
        </Typography>
        <LinearProgress />
      </Stack>
    )
  }

  function renderParametersBody() {
    return (
      <Stack spacing={3}>
        <WorkloadParametersStep {...stepProps} />
        {configFields.length > 0 && (
          <Box data-testid="install-config-section">
            <Typography variant="subtitle2" color="textSecondary" gutterBottom>
              Plugin configuration
            </Typography>
            <Stack spacing={2}>
              <PluginConfigFields
                fields={configFields}
                config={config}
                onChange={(name, value) => {
                  setConfig((c) => ({ ...c, [name]: value }))
                  setConfigDirty(true)
                }}
                disabled={deployBusy}
                hostTokens={requestedHosts}
                invalidFields={serverInvalidFields}
                revealErrors={revealConfigErrors}
              />
            </Stack>
          </Box>
        )}
      </Stack>
    )
  }

  function renderStep() {
    switch (activeStepId) {
      case 'consent':
        return (
          <Stack spacing={3}>
            {isUpdate ? (
              <>
                <UpdateIdentityHeader
                  instanceName={updateForInstanceName ?? null}
                  currentVersion={currentVersion ?? null}
                  targetVersion={version}
                />
                <PluginUpdateConsentDiff
                  preview={consentPreview}
                  asks={updateAsks}
                  checkedAsks={{
                    grantedCodes,
                    grantedDeviceTypes: grantedTypes,
                    grantedHosts,
                  }}
                  onAsksChange={(next) => {
                    setGrantedCodes(next.grantedCodes)
                    setGrantedTypes(next.grantedDeviceTypes)
                    setGrantedHosts(next.grantedHosts)
                  }}
                  fullPrivileges={requested.map((r) => r.code)}
                  disabled={deployBusy}
                  configFields={labelFields}
                />
              </>
            ) : (
              <>
                {createsFirstInstance && (
                  <>
                    <TextField
                      label="Instance display name"
                      value={displayName}
                      onChange={(e) => setDisplayName(e.target.value)}
                      placeholder={manifest?.displayName ?? version ?? ''}
                      slotProps={{ htmlInput: { 'aria-label': 'plugin instance display name' } }}
                    />
                    <FormControlLabel
                      control={
                        <Switch
                          checked={isEnabled}
                          onChange={(_, v) => setIsEnabled(v)}
                          slotProps={{ input: { 'aria-label': 'enable plugin after install' } }}
                        />
                      }
                      label="Enable immediately after install"
                    />
                  </>
                )}
                <Box>
                  <Typography variant="subtitle2" color="textSecondary" gutterBottom>
                    Permissions &amp; device access
                  </Typography>
                  <PluginPermissionConsent
                    requestedPermissions={requested}
                    requestedDeviceTypes={requestedTypes}
                    requestedHosts={requestedHosts}
                    checkedCodes={grantedCodes}
                    checkedDeviceTypes={grantedTypes}
                    checkedHosts={grantedHosts}
                    onChangeCodes={setGrantedCodes}
                    onChangeDeviceTypes={setGrantedTypes}
                    onChangeHosts={setGrantedHosts}
                    disabled={deployBusy}
                    configFields={labelFields}
                  />
                </Box>
              </>
            )}
            <WorkloadConsentStep {...stepProps} />
          </Stack>
        )
      case 'provider':
        return <WorkloadProviderStep {...stepProps} />
      case 'prerequisites':
        if (updateParamsPending) return renderUpdateParamsGate()
        return (
          <WorkloadPrerequisitesStep
            {...stepProps}
            parametersStepPrecedes={steps.includes('parameters')}
          />
        )
      case 'parameters':
        if (updateParamsPending) return renderUpdateParamsGate()
        return renderParametersBody()
      case 'resources':
        return (
          <WorkloadResourcesUpdateStep
            workloads={adoptableResourceWorkloads}
            fromVersion={consentPreview?.fromVersion ?? null}
            toVersion={consentPreview?.toVersion ?? null}
            adopted={adoptedResourceWorkloadIds}
            onToggle={toggleResourceAdoption}
            onValidityChange={stepProps.onValidityChange}
          />
        )
      case 'deploy':
        if (updateParamsPending) return renderUpdateParamsGate()
        return (
          <Stack spacing={3}>
            {isUpdate && (
              <UpdateIdentityHeader
                instanceName={updateForInstanceName ?? null}
                currentVersion={currentVersion ?? null}
                targetVersion={version}
              />
            )}
            {cleanUpdate && (
              <Typography variant="body2" color="textSecondary" data-testid="update-clean-summary">
                No changes to permissions, privileges, or configuration.
              </Typography>
            )}
            {isUpdate && !steps.includes('parameters') && (
              <Box>
                <Button
                  size="small"
                  onClick={() => setShowUpdateParameters((v) => !v)}
                  data-testid="update-parameters-toggle"
                >
                  {showUpdateParameters ? 'Hide parameters' : 'Show parameters'}
                </Button>
                <Collapse in={showUpdateParameters} unmountOnExit>
                  <Box sx={{ mt: 1 }}>{renderParametersBody()}</Box>
                </Collapse>
              </Box>
            )}
            <WorkloadDeployStep
              {...stepProps}
              install={deployInstallState}
              onDeploy={() => deploy()}
              onRetry={retryDeploy}
              consentInherited={consentInherited}
            />
          </Stack>
        )
      default:
        return null
    }
  }

  return (
    <>
      <Dialog open={open} onClose={onClose} fullWidth maxWidth="md">
        <DialogTitle>{title ?? 'Install plugin from release'}</DialogTitle>
        <DialogContent>
          {sourceSwitchFrom && <SourceSwitchNotice fromSlug={sourceSwitchFrom} version={version} />}
          {diffPending ? renderUpdateDiffGate() : (
            <>
              <Stepper activeStep={activeStepIndex} sx={{ pt: 1, pb: 3 }}>
                {steps.map((id) => (
                  <Step key={id}>
                    <StepLabel>{STEP_LABELS[id]}</StepLabel>
                  </Step>
                ))}
              </Stepper>
              {renderStep()}
              {!stepValidity.canAdvance && stepValidity.blockingReason && !isLast && (
                <Typography
                  variant="caption"
                  color="textSecondary"
                  sx={{ display: 'block', mt: 2 }}
                  data-testid="wizard-blocking-reason"
                >
                  {stepValidity.blockingReason}
                </Typography>
              )}
            </>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose} disabled={deployBusy}>
            {installCommitted ? 'Close' : 'Cancel'}
          </Button>
          <Button
            onClick={() => setActiveIndex(Math.max(0, activeStepIndex - 1))}
            disabled={activeStepIndex === 0 || deployBusy || installCommitted}
            data-testid="wizard-back"
          >
            Back
          </Button>
          {!isLast && (
            <Button
              variant="contained"
              onClick={handleNext}
              disabled={!canAdvance}
              data-testid="wizard-next"
            >
              Next
            </Button>
          )}
        </DialogActions>
      </Dialog>

      <PluginInstallAnomalyModal
        open={pendingAnomalies !== null}
        anomalies={pendingAnomalies ?? []}
        busy={deployBusy}
        configFields={labelFields}
        onClose={() => setPendingAnomalies(null)}
        onConfirm={(codes) => {
          setPendingAnomalies(null)
          deploy(codes)
        }}
      />

      <Snackbar
        open={restartSnackbarOpen}
        autoHideDuration={10000}
        onClose={() => setRestartSnackbarOpen(false)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="warning"
          onClose={() => setRestartSnackbarOpen(false)}
          data-testid="install-requires-restart-snackbar"
        >
          Installed, but this plugin could not load yet — restart the service to activate it.
        </Alert>
      </Snackbar>

      <Snackbar
        open={instanceFailureReason !== null}
        onClose={(_event, reason) => {
          if (reason !== 'clickaway') setInstanceFailureReason(null)
        }}
        anchorOrigin={INSTANCE_WARNING_ANCHOR}
      >
        <Alert
          severity="warning"
          onClose={() => setInstanceFailureReason(null)}
          data-testid="wizard-install-instance-not-created-snackbar"
        >
          Installed, but the instance was not created — {instanceFailureReason} Add its instance in
          Integrations to deploy its workloads.
        </Alert>
      </Snackbar>

      <Snackbar
        open={hostUpgradeReason !== null}
        onClose={(_event, reason) => {
          if (reason !== 'clickaway') setHostUpgradeReason(null)
        }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="error"
          onClose={() => setHostUpgradeReason(null)}
          data-testid="install-host-upgrade-snackbar"
        >
          Installed, but this backend is too old to run it — {hostUpgradeReason} Upgrade the backend;
          restarting the service will not help.
        </Alert>
      </Snackbar>

      <Snackbar
        open={artifactRejectedReason !== null}
        onClose={(_event, reason) => {
          if (reason !== 'clickaway') setArtifactRejectedReason(null)
        }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="error"
          onClose={() => setArtifactRejectedReason(null)}
          data-testid="install-artifact-rejected-snackbar"
        >
          Installed, but this backend refused the artifact — {artifactRejectedReason}. Install a different
          version, or remove the conflict it names.
        </Alert>
      </Snackbar>
    </>
  )
}
