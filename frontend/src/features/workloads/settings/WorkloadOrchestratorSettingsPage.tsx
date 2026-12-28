import { useState, type ReactElement, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import Grid from '@mui/material/Grid'
import IconButton from '@mui/material/IconButton'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteOutlineIcon from '@mui/icons-material/DeleteOutlined'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import { InfoTip } from '../../../components/InfoTip'
import { ManagedCheckbox, ManagedSection, ManagedTextField } from '../../../components/ManagedSection'
import { useManagedReadOnly } from '../../../lib/managedReadOnly'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { apiClient } from '../../../lib/api'
import { ApiError, isFeatureManagedCode } from '../../../lib/apiErrors'
import { hasPermission, useCanManageIntegrations, useCanViewIntegrations, useIsCapabilityOn, useIsFeatureManaged, usePermissions } from '../../auth/authStore'
import { ManagedFeatureNotice } from '../../../components/ManagedFeatureNotice'
import { featureKeys } from '../../../contracts/featureKeys'
import { IntegrationsPageShell } from '../../admin/integrations/shared'
import { workloadQueryKeys } from '../queryKeys'
import { providerLabel } from '../providerLabels'
import { workloadOrchestratorSettingsWritableSchema } from '../../../contracts/workloadContracts'
import type { WorkloadProvider } from '../../../contracts/workloadProvider'
import type {
  WorkloadManagedSecret,
  WorkloadManagedState,
  WorkloadProviderInfo,
  WorkloadSettingsRefusalResponse,
  WorkloadSettingsResponse,
} from '../../../contracts/generated/workloads'
import { ProviderProbePanel } from './ProviderProbePanel'
import { RetainedDataPanel } from './RetainedDataPanel'
import { GatewayStatusPanel } from './GatewayStatusPanel'
import { AdoptWorkloadCard } from './AdoptWorkloadCard'
import { WorkloadOrphansCard } from './WorkloadOrphansCard'
import { providerHasOrphanCheck } from '../providerCapabilities'
import {
  ManagedFeatureStatus,
  ManagedSecretValue,
  ProviderSwitchPendingBanner,
} from './ManagedWorkloadSettings'
import { managedSecretFor } from './managedSecrets'
import {
  buildProviderEntry,
  buildSelection,
  draftFromSettings,
  extractSettingsRefusal,
  extractSettingsValidationError,
  registryCredentialsAreValid,
  settingsFromResponse,
  validateRegistryCredentials,
  type RegistryCredentialDraft,
  type SettingsDraft,
} from './settingsDraft'

type SectionKey = 'selection' | 'kubernetes' | 'docker' | 'manual'

interface SectionFailure {
  source: string
  message: string
  validation: string | null
  refusal: WorkloadSettingsRefusalResponse | null
}

function failureFrom(source: string, error: unknown): SectionFailure {
  return {
    source,
    message: error instanceof Error ? error.message : 'The settings could not be saved.',
    validation: extractSettingsValidationError(error),
    refusal: extractSettingsRefusal(error),
  }
}

function HelpTip({ text, label }: { text: ReactNode; label?: string }) {
  return (
    <InfoTip
      title={text}
      label={label ? `Help: ${label}` : 'Help'}
      icon={<InfoOutlinedIcon sx={{ color: 'text.disabled', fontSize: 18 }} />}
      sx={{ p: 0.25 }}
    />
  )
}

function helpInput(text: ReactNode, label: string) {
  return {
    input: {
      endAdornment: (
        <InputAdornment position="end">
          <HelpTip text={text} label={label} />
        </InputAdornment>
      ),
    },
  }
}

function SectionHeading({ title, help }: { title: string; help: ReactNode }) {
  return (
    <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
      <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
        {title}
      </Typography>
      <HelpTip text={help} label={title} />
    </Stack>
  )
}

function CheckboxWithHelp({ control, text, help }: { control: ReactElement; text: string; help: ReactNode }) {
  return (
    <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
      <FormControlLabel control={control} label={text} sx={{ mr: 0 }} />
      <HelpTip text={help} label={text} />
    </Stack>
  )
}

function CollapsedSection({ title, subtitle, children }: { title: string; subtitle?: string; children: ReactNode }) {
  return (
    <Accordion
      disableGutters
      elevation={0}
      square
      sx={{ bgcolor: 'transparent', '&::before': { display: 'none' } }}
    >
      <AccordionSummary expandIcon={<ExpandMoreIcon />} sx={{ px: 0, minHeight: 0 }}>
        <Box>
          <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
            {title}
          </Typography>
          {subtitle && (
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
              {subtitle}
            </Typography>
          )}
        </Box>
      </AccordionSummary>
      <AccordionDetails sx={{ px: 0, pt: 0 }}>{children}</AccordionDetails>
    </Accordion>
  )
}

const PROVIDER_SECTION_HELP: Partial<Record<WorkloadProvider, ReactNode>> = {
  kubernetes:
    'Deploy workload sidecars as Kubernetes Deployments in a cluster — the recommended production runtime. Sidecars reach the backend over the in-cluster Service.',
  docker:
    'Deploy workload sidecars as containers on a single Docker host — for a non-Kubernetes, single-node install.',
  manual:
    'Reeve deploys nothing — you run each sidecar by hand from a rendered artifact, and it connects back to the external gateway URL you configure.',
}

function configuredSettings(response: WorkloadSettingsResponse) {
  const { workloadOrchestrator, workloadProviders } = response
  return workloadOrchestrator && workloadProviders
    ? settingsFromResponse({ workloadOrchestrator, workloadProviders })
    : null
}

function ProviderSummaryCard({ response }: { response: WorkloadSettingsResponse }) {
  return (
    <Card elevation={1} sx={{ borderRadius: 2 }} data-testid="provider-summary">
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Provider configuration
        </Typography>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
          <Typography variant="body2" color="textSecondary">
            Effective provider:
          </Typography>
          <Chip size="small" color="primary" label={providerLabel(response.effectiveProvider, response.providers)} />
          {response.reconciliationPaused ? <Chip size="small" color="warning" label="Reconciliation paused" /> : null}
        </Stack>
      </CardContent>
    </Card>
  )
}

function initialDraft(writableSettings: Parameters<typeof draftFromSettings>[0] | null): SettingsDraft | null {
  return writableSettings ? draftFromSettings(writableSettings) : null
}

function isManagedFeatureConflict(error: unknown): boolean {
  return error instanceof ApiError && error.status === 409 && isFeatureManagedCode(error.errorCode)
}

function mergeSavedSection(base: SettingsDraft, fresh: SettingsDraft, section: SectionKey): SettingsDraft {
  return { ...base, [section]: fresh[section] }
}

function readSettings(response: WorkloadSettingsResponse | undefined) {
  const configured = response ? configuredSettings(response) : null
  const parse = configured ? workloadOrchestratorSettingsWritableSchema.safeParse(configured) : null
  return {
    configured,
    writableSettings: parse?.success ? parse.data : null,
    parseError:
      parse && !parse.success
        ? new Error('The orchestrator settings could not be read (unexpected shape). Reload, or check the server version.')
        : null,
  }
}

function OrchestratorPanels({
  response,
  canManage,
  canApprove,
}: {
  response: WorkloadSettingsResponse
  canManage: boolean
  canApprove: boolean
}) {
  return (
    <>
      {canManage || canApprove ? (
        <ProviderProbePanel provider={response.effectiveProvider} providers={response.providers} canApprove={canApprove} />
      ) : null}

      <RetainedDataPanel canApprove={canApprove} canManage={canManage} />

      <GatewayStatusPanel />

      {canManage ? (
        <>
          <AdoptWorkloadCard canApprove={canApprove} />
          {providerHasOrphanCheck(response.effectiveProvider) && <WorkloadOrphansCard />}
        </>
      ) : null}
    </>
  )
}

export default function WorkloadOrchestratorSettingsPage() {
  const permissions = usePermissions()
  const canView = useCanViewIntegrations()
  const canManage = useCanManageIntegrations()
  const canApprove = hasPermission('workloads.approve', permissions)
  const queryClient = useQueryClient()

  const settingsQuery = useQuery({
    queryKey: workloadQueryKeys.orchestratorSettings,
    queryFn: ({ signal }) => apiClient.workloads.orchestratorSettings.get(signal),
    enabled: canView,
  })

  const [draft, setDraft] = useState<SettingsDraft | null>(null)
  const [failure, setFailure] = useState<SectionFailure | null>(null)
  const providersFlagged = useIsFeatureManaged(featureKeys.workloadProviders)
  const orchestratorFlagged = useIsFeatureManaged(featureKeys.workloadOrchestrator)

  function refreshWhenManaged(error: unknown) {
    if (isManagedFeatureConflict(error)) {
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.orchestratorSettings })
    }
  }

  const response = settingsQuery.data
  const { configured, writableSettings, parseError: settingsParseError } = readSettings(response)

  const effectiveDraft: SettingsDraft | null =
    draft ?? initialDraft(writableSettings)

  function updateDraft(updater: (current: SettingsDraft) => SettingsDraft) {
    setDraft((current) => {
      const base = current ?? initialDraft(writableSettings)
      return base ? updater(base) : base
    })
  }

  function acceptSaved(saved: WorkloadSettingsResponse, section: SectionKey) {
    queryClient.setQueryData(workloadQueryKeys.orchestratorSettings, saved)
    void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.orchestratorSettings })
    const reparsed = workloadOrchestratorSettingsWritableSchema.safeParse(configuredSettings(saved))
    if (!reparsed.success) {
      return
    }
    const fresh = draftFromSettings(reparsed.data)
    setDraft((current) => {
      const base = current ?? fresh
      return mergeSavedSection(base, fresh, section)
    })
  }

  const selectionMutation = useMutation({
    mutationFn: () => {
      if (!effectiveDraft) {
        throw new Error('Settings are not loaded.')
      }
      return apiClient.workloads.orchestratorSettings.saveSelection(buildSelection(effectiveDraft))
    },
    onMutate: () => setFailure(null),
    onSuccess: (saved) => acceptSaved(saved, 'selection'),
    onError: (error) => {
      setFailure(failureFrom('selection', error))
      refreshWhenManaged(error)
    },
  })

  const providerMutation = useMutation({
    mutationFn: (provider: WorkloadProvider) => {
      const entry = effectiveDraft ? buildProviderEntry(provider, effectiveDraft) : null
      if (!entry) {
        throw new Error(`The ${provider} provider has no settings form.`)
      }
      return apiClient.workloads.orchestratorSettings.saveProvider(provider, entry)
    },
    onMutate: () => setFailure(null),
    onSuccess: (saved, provider) => acceptSaved(saved, provider as SectionKey),
    onError: (error, provider) => {
      setFailure(failureFrom(provider, error))
      refreshWhenManaged(error)
    },
  })

  const pauseMutation = useMutation({
    mutationFn: (paused: boolean) => apiClient.workloads.orchestratorSettings.setReconciliationPaused(paused),
    onMutate: () => setFailure((current) => (current?.source === 'pause' ? null : current)),
    onSuccess: (saved) => {
      queryClient.setQueryData(workloadQueryKeys.orchestratorSettings, saved)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.orchestratorSettings })
    },
    onError: (error) => setFailure(failureFrom('pause', error)),
  })

  const savingProvider = providerMutation.isPending ? providerMutation.variables : null
  const loadError = (settingsQuery.error instanceof Error ? settingsQuery.error : null) ?? settingsParseError

  return (
    <IntegrationsPageShell
      title="Workload orchestrator"
      subtitle="How Reeve deploys containerized workloads, and retained volumes."
      error={loadError}
      canManage={canView}
      requirement="The current role includes neither the integrations.view nor the integrations.manage permission."
    >
      {settingsQuery.isLoading ? (
        <Typography variant="body2" color="textSecondary">
          Loading orchestrator settings…
        </Typography>
      ) : response && (effectiveDraft || !configured) ? (
        <>
          {effectiveDraft ? (
          <ProviderConfigCard
            draft={effectiveDraft}
            providers={response.providers}
            effectiveProvider={response.effectiveProvider}
            autoDetected={response.autoDetected}
            hasStoredCredentialCount={(writableSettings?.providers?.docker?.registryCredentials ?? []).length}
            updateDraft={updateDraft}
            canApprove={canApprove}
            credentialErrors={validateRegistryCredentials(effectiveDraft)}
            credentialsValid={registryCredentialsAreValid(effectiveDraft)}
            paused={pauseMutation.isPending ? pauseMutation.variables : response.reconciliationPaused}
            pauseSaving={pauseMutation.isPending}
            onTogglePause={(paused) => pauseMutation.mutate(paused)}
            onSaveSelection={() => selectionMutation.mutate()}
            selectionSaving={selectionMutation.isPending}
            onSaveProvider={(provider) => providerMutation.mutate(provider)}
            savingProvider={savingProvider}
            failure={failure}
            managed={response.managed ?? null}
            providersManaged={providersFlagged || !!response.managed?.providers}
            selectionManaged={orchestratorFlagged || !!response.managed?.orchestrator}
          />
          ) : (
            <ProviderSummaryCard response={response} />
          )}

          <OrchestratorPanels response={response} canManage={canManage} canApprove={canApprove} />
        </>
      ) : null}
    </IntegrationsPageShell>
  )
}

function ProviderConfigCard({
  draft,
  providers,
  effectiveProvider,
  autoDetected,
  hasStoredCredentialCount,
  updateDraft,
  canApprove,
  credentialErrors,
  credentialsValid,
  paused,
  pauseSaving,
  onTogglePause,
  onSaveSelection,
  selectionSaving,
  onSaveProvider,
  savingProvider,
  failure,
  managed,
  providersManaged,
  selectionManaged,
}: {
  draft: SettingsDraft
  providers: WorkloadProviderInfo[]
  effectiveProvider: WorkloadProvider
  autoDetected: boolean
  hasStoredCredentialCount: number
  updateDraft: (updater: (current: SettingsDraft) => SettingsDraft) => void
  canApprove: boolean
  credentialErrors: Map<number, string>
  credentialsValid: boolean
  paused: boolean
  pauseSaving: boolean
  onTogglePause: (paused: boolean) => void
  onSaveSelection: () => void
  selectionSaving: boolean
  onSaveProvider: (provider: WorkloadProvider) => void
  savingProvider: WorkloadProvider | null
  failure: SectionFailure | null
  managed: WorkloadManagedState | null
  providersManaged: boolean
  selectionManaged: boolean
}) {
  const workloadOperationsOn = useIsCapabilityOn('workloadOperations')
  const [confirmingPause, setConfirmingPause] = useState(false)
  const secrets = managed?.secrets ?? []
  const configured = providersManaged ? (managed?.configuredProviders ?? null) : null
  const selectableProviders = configured
    ? providers.filter((p) => configured.includes(p.provider) || p.provider === draft.selection.provider)
    : providers
  const activeProvider: WorkloadProvider = draft.selection.provider ?? effectiveProvider
  const kubeconfigError =
    failure?.source === 'kubernetes' && draft.kubernetes.connectionMode === 'remoteKubeconfig'
      ? failure.validation
      : null
  const providerSections: Partial<Record<WorkloadProvider, ReactNode>> = {
    kubernetes: <KubernetesFields draft={draft} updateDraft={updateDraft} kubeconfigError={kubeconfigError} secrets={secrets} />,
    docker: (
      <DockerFields
        draft={draft}
        updateDraft={updateDraft}
        hasStoredCredentialCount={hasStoredCredentialCount}
        credentialErrors={credentialErrors}
        secrets={secrets}
      />
    ),
    manual: <ManualFields draft={draft} updateDraft={updateDraft} />,
  }
  const inactiveProviders = (Object.keys(providerSections) as WorkloadProvider[]).filter((p) => p !== activeProvider)

  const providerSaveBar = (provider: WorkloadProvider) => {
    const saving = savingProvider === provider
    const credentialsBlock = provider === 'docker' && !credentialsValid
    const sectionFailure = failure?.source === provider ? failure : null
    return (
      <Box sx={{ mt: 2 }}>
        <SectionFailureAlerts failure={sectionFailure} providers={providers} hideValidation={provider === 'kubernetes' && kubeconfigError != null} />
        <Button
          type="submit"
          variant="contained"
          disabled={saving || !canApprove || credentialsBlock}
          data-testid={`save-${provider}`}
        >
          {saving ? 'Saving…' : `Save ${providerLabel(provider, providers)} settings`}
        </Button>
        {!canApprove && (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
            Saving {providerLabel(provider, providers)} settings requires the <code>workloads.approve</code> permission.
          </Typography>
        )}
        {canApprove && credentialsBlock && (
          <Typography variant="caption" color="errorText" sx={{ display: 'block', mt: 1 }} data-testid="credentials-invalid-hint">
            Fix the highlighted registry credential(s) before saving — a credential must have a token or be removed.
          </Typography>
        )}
      </Box>
    )
  }
  const providerForm = (provider: WorkloadProvider) => (
    <Box
      component="form"
      onSubmit={(e) => {
        e.preventDefault()
        if (providersManaged) return
        onSaveProvider(provider)
      }}
    >
      <ManagedSection managed={providersManaged}>{providerSections[provider]}</ManagedSection>
      {!providersManaged && providerSaveBar(provider)}
    </Box>
  )

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Provider configuration
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Orchestration provider
        </Typography>

        <Stack direction="row" spacing={1} sx={{ mb: 2, alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
          <Typography variant="body2" color="textSecondary">
            Effective provider:
          </Typography>
          <Chip
            size="small"
            color="primary"
            label={providerLabel(effectiveProvider, providers)}
            data-testid="effective-provider"
          />
          {autoDetected && <Chip size="small" variant="outlined" label="Auto-detected" />}
        </Stack>

        {managed && (
          <Stack spacing={1.5} sx={{ mb: 2.5 }}>
            {managed.switchPending && <ProviderSwitchPendingBanner pending={managed.switchPending} providers={providers} />}
            {managed.providers && <ManagedFeatureStatus title="Provider entries (managed)" state={managed.providers} />}
            {managed.orchestrator && <ManagedFeatureStatus title="Provider selection (managed)" state={managed.orchestrator} />}
          </Stack>
        )}

        <Stack spacing={2.5}>
          <Box>
            <CheckboxWithHelp
              control={
                <Checkbox
                  checked={paused}
                  disabled={pauseSaving || !canApprove || !workloadOperationsOn}
                  onChange={(e) => (e.target.checked ? setConfirmingPause(true) : onTogglePause(false))}
                />
              }
              text='Pause reconciliation (stop applying desired state until resumed)'
              help='Freeze the orchestrator: running workloads keep running, but installs, updates, and drift repair are NOT applied until you resume. Useful during maintenance. Pausing takes effect once you confirm it; resuming takes effect as soon as you untick it. It is saved on its own, independently of the sections below.'
            />
            <ConfirmDialog
              open={confirmingPause}
              title="Pause reconciliation?"
              message="Running workloads keep running, but no install, update or drift repair is applied to any workload until you resume."
              confirmLabel="Pause reconciliation"
              busy={pauseSaving}
              onConfirm={() => {
                if (pauseSaving) return
                setConfirmingPause(false)
                onTogglePause(true)
              }}
              onCancel={() => setConfirmingPause(false)}
            />
            {workloadOperationsOn ? null : <CapabilitySwitchedOffNotice sx={{ mt: 1 }} />}
            <SectionFailureAlerts failure={failure?.source === 'pause' ? failure : null} providers={providers} />
          </Box>

          <Divider />

          <Box
            component="form"
            onSubmit={(e) => {
              e.preventDefault()
              if (selectionManaged) return
              onSaveSelection()
            }}
          >
            <Stack spacing={2.5}>
              {selectionManaged && <ManagedFeatureNotice sx={{ mb: 0 }} />}
              <ManagedSection managed={selectionManaged}>
              <Stack spacing={2.5}>
              <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
                <FormControl size="small" sx={{ maxWidth: 360, flexGrow: 1 }}>
                  <InputLabel id="workload-provider-label">Provider</InputLabel>
                  <Select
                    labelId="workload-provider-label"
                    label="Provider"
                    disabled={selectionManaged}
                    value={draft.selection.provider ?? '__auto__'}
                    onChange={(e) =>
                      updateDraft((c) => ({
                        ...c,
                        selection: {
                          ...c.selection,
                          provider: e.target.value === '__auto__' ? null : (e.target.value as WorkloadProvider),
                        },
                      }))
                    }
                  >
                    <MenuItem value="__auto__">Auto-detect</MenuItem>
                    {selectableProviders.map((p) => (
                      <MenuItem key={p.provider} value={p.provider} disabled={!p.compiledIn}>
                        {providerLabel(p.provider, providers)}
                        {!p.compiledIn ? ` — ${p.unavailableReason ?? 'not available in this build'}` : ''}
                      </MenuItem>
                    ))}
                  </Select>
                </FormControl>
                <HelpTip
                  text="Which runtime deploys workload sidecars. Auto-detect picks the best available (Kubernetes when running in a cluster, otherwise Docker). Switching is refused while instances still run on the current provider — uninstall (with data retention) and reinstall to move them."
                  label="Provider"
                />
              </Stack>

              <CollapsedSection
                title="Registry mirrors"
                subtitle="Optional — digest-preserving rewrite rules applied before an image is pulled (Kubernetes and Docker). Saved with the selection."
              >
                <MirrorsFields draft={draft} updateDraft={updateDraft} />
              </CollapsedSection>
              </Stack>
              </ManagedSection>

              <SectionFailureAlerts failure={failure?.source === 'selection' ? failure : null} providers={providers} />

              {!selectionManaged && (
              <Box>
                <Button
                  type="submit"
                  variant="contained"
                  disabled={selectionSaving || !canApprove}
                  data-testid="save-selection"
                >
                  {selectionSaving ? 'Saving…' : 'Save provider selection'}
                </Button>
                {!canApprove && (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
                    Saving the provider selection requires the <code>workloads.approve</code> permission.
                  </Typography>
                )}
              </Box>
              )}
            </Stack>
          </Box>

          <Divider />
          <Box>
            {providersManaged && <ManagedFeatureNotice sx={{ mb: 2 }} />}
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1.5, flexWrap: 'wrap', rowGap: 0.5 }}>
              <SectionHeading title={providerLabel(activeProvider, providers)} help={PROVIDER_SECTION_HELP[activeProvider] ?? 'A provider registered by an installed package.'} />
              <Chip size="small" variant="outlined" color="primary" label="in use" data-testid="active-provider-section" />
            </Stack>
            {providerSections[activeProvider] ? (
              providerForm(activeProvider)
            ) : (
              <Typography variant="body2" color="textSecondary" data-testid="package-provider-note">
                This provider ships in an installed package and has no form here; its settings live under
                its own key in the orchestrator settings.
              </Typography>
            )}
          </Box>

          <Divider />
          {inactiveProviders.map((p) => (
            <CollapsedSection
              key={p}
              title={`${providerLabel(p, providers)} settings`}
              subtitle={`Not used with the ${providerLabel(activeProvider, providers)} provider — expand only to pre-configure before switching.`}
            >
              {providerForm(p)}
            </CollapsedSection>
          ))}
        </Stack>
      </CardContent>
    </Card>
  )
}

function KubernetesFields({
  draft,
  updateDraft,
  kubeconfigError,
  secrets,
}: {
  draft: SettingsDraft
  updateDraft: (updater: (current: SettingsDraft) => SettingsDraft) => void
  kubeconfigError: string | null
  secrets: WorkloadManagedSecret[]
}) {
  const readOnly = useManagedReadOnly()
  const kubeconfigSecret = managedSecretFor(secrets, 'Kubernetes:Kubeconfig')
  const k = draft.kubernetes
  function set<K extends keyof SettingsDraft['kubernetes']>(key: K, value: SettingsDraft['kubernetes'][K]) {
    updateDraft((c) => ({ ...c, kubernetes: { ...c.kubernetes, [key]: value } }))
  }
  function setKubeconfig(value: string) {
    updateDraft((c) => ({ ...c, kubernetes: { ...c.kubernetes, kubeconfig: value, kubeconfigMasked: false } }))
  }
  const isRemote = k.connectionMode === 'remoteKubeconfig'
  return (
    <Grid container spacing={1.5}>
      <Grid size={{ xs: 12 }}>
        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
          <FormControl size="small" sx={{ maxWidth: 360, flexGrow: 1 }}>
            <InputLabel id="k8s-connection-mode-label">Connection</InputLabel>
            <Select
              labelId="k8s-connection-mode-label"
              label="Connection"
              value={k.connectionMode}
              onChange={(e) => set('connectionMode', e.target.value as SettingsDraft['kubernetes']['connectionMode'])}
              data-testid="k8s-connection-mode"
              disabled={readOnly}
            >
              <MenuItem value="inCluster">In-cluster (default)</MenuItem>
              <MenuItem value="remoteKubeconfig">Remote cluster (kubeconfig)</MenuItem>
            </Select>
          </FormControl>
          <HelpTip
            text="How the backend reaches the cluster. In-cluster uses the backend pod's own ServiceAccount (the production default). Remote cluster connects to a DIFFERENT cluster using a kubeconfig you paste below — for a backend that runs outside the target cluster (e.g. a docker-compose backend managing a k8s cluster)."
            label="Connection"
          />
        </Stack>
      </Grid>

      {isRemote && (
        <>
          <Grid size={{ xs: 12 }}>
            {kubeconfigSecret ? (
              <ManagedSecretValue secret={kubeconfigSecret} label="Kubeconfig" testId="managed-secret-kubeconfig" />
            ) : (
            <ManagedTextField
              label="Kubeconfig"
              size="small"
              fullWidth
              multiline
              minRows={6}
              type="text"
              value={k.kubeconfig}
              placeholder={k.kubeconfigMasked ? '(unchanged — stored kubeconfig kept)' : 'Paste a self-contained kubeconfig (embedded cert/token data)'}
              onChange={(e) => setKubeconfig(e.target.value)}
              error={!!kubeconfigError}
              helperText={
                kubeconfigError ??
                (readOnly
                  ? undefined
                  : k.kubeconfigMasked
                  ? 'Masked — the stored kubeconfig is kept. Replace the text to change it.'
                  : 'Must be self-contained: embed the credentials and CA as inline *-data (base64), never *-file path references — the backend cannot read the operator’s filesystem. See the remote-cluster setup guide.')
              }
              data-testid="k8s-kubeconfig"
              slotProps={{ htmlInput: { style: { fontFamily: 'monospace' }, spellCheck: false } }}
            />
            )}
          </Grid>
          <Grid size={{ xs: 12, sm: 6 }}>
            <ManagedTextField
              label="Context"
              size="small"
              fullWidth
              value={k.kubeconfigContext}
              onChange={(e) => set('kubeconfigContext', e.target.value)}
              helperText="Leave blank to use the kubeconfig's current-context."
              slotProps={helpInput(
                "Which context inside the kubeconfig to use. Leave blank to use the kubeconfig's own current-context. An unknown context name is rejected on save.",
                'Context',
              )}
            />
          </Grid>
        </>
      )}

      <Grid size={{ xs: 12, sm: 6 }}>
        <ManagedTextField
          label="Namespace"
          size="small"
          fullWidth
          value={k.namespace}
          onChange={(e) => set('namespace', e.target.value)}
          slotProps={helpInput(
            "The Kubernetes namespace workload pods are created in. Leave blank to use the backend's own namespace.",
            'Namespace',
          )}
        />
      </Grid>
      <Grid size={{ xs: 12, sm: 6 }}>
        <ManagedTextField
          label="Default storage class"
          size="small"
          fullWidth
          value={k.defaultStorageClassName}
          onChange={(e) => set('defaultStorageClassName', e.target.value)}
          slotProps={helpInput(
            "StorageClass for workload PVCs when a workload doesn't request one. Blank uses the cluster default — which fails if the cluster has no default StorageClass.",
            'Default storage class',
          )}
        />
      </Grid>
      <Grid size={{ xs: 12, sm: 6 }}>
        <ManagedTextField
          label="Image pull secret name"
          size="small"
          fullWidth
          value={k.imagePullSecretName}
          onChange={(e) => set('imagePullSecretName', e.target.value)}
          slotProps={helpInput(
            'Name of an existing imagePullSecret in the namespace. Attached to every workload pod so it can pull images from a private registry.',
            'Image pull secret name',
          )}
        />
      </Grid>
      <Grid size={{ xs: 12, sm: 6 }}>
        <ManagedTextField
          label="Gateway URL"
          size="small"
          fullWidth
          placeholder="auto-derived from the namespace"
          value={k.gatewayUrl}
          onChange={(e) => updateDraft((c) => ({ ...c, kubernetes: { ...c.kubernetes, gatewayUrl: e.target.value } }))}
          slotProps={helpInput(
            'In-cluster base URL the sidecar connects back to (the /ws/workloads/{id} path is appended for you). Leave blank to auto-derive ws://<backend Service>.<backend namespace>.svc.cluster.local on port 80 — the Helm chart supplies its own Service name. Set it for a reverse proxy, in-cluster TLS, a backend Service on another port, or adapters in a different cluster from the backend.',
            'Gateway URL',
          )}
        />
      </Grid>
      <Grid size={{ xs: 12 }}>
        <CheckboxWithHelp
          control={
            <ManagedCheckbox
              checked={k.allowUnsupportedOverrides}
              onChange={(e) => set('allowUnsupportedOverrides', e.target.checked)}
            />
          }
          text='Allow unsupported pod-spec overrides (dangerous)'
          help='Let a workload apply a raw pod-spec patch (unsupportedPodPatch). Powerful but unvalidated — a bad patch can break the pod or bypass safety. Leave off unless you fully trust the plugin. When off, the patch of a workload is skipped and the workload shows a degradation, effective at its next apply. A patch that would escalate past the spec of the workload is skipped even when on.'
        />
      </Grid>
    </Grid>
  )
}

function DockerFields({
  draft,
  updateDraft,
  hasStoredCredentialCount,
  credentialErrors,
  secrets,
}: {
  draft: SettingsDraft
  updateDraft: (updater: (current: SettingsDraft) => SettingsDraft) => void
  hasStoredCredentialCount: number
  credentialErrors: Map<number, string>
  secrets: WorkloadManagedSecret[]
}) {
  const readOnly = useManagedReadOnly()
  const d = draft.docker
  function set<K extends keyof SettingsDraft['docker']>(key: K, value: SettingsDraft['docker'][K]) {
    updateDraft((c) => ({ ...c, docker: { ...c.docker, [key]: value } }))
  }
  function setCredentials(credentials: RegistryCredentialDraft[]) {
    set('registryCredentials', credentials)
  }
  return (
    <Box>
      <Grid container spacing={1.5}>
        <Grid size={{ xs: 12, sm: 4 }}>
          <ManagedTextField
            label="Socket URI"
            size="small"
            fullWidth
            value={d.socketUri}
            onChange={(e) => set('socketUri', e.target.value)}
            slotProps={helpInput(
              'Docker daemon endpoint, e.g. unix:///var/run/docker.sock or tcp://host:2375. Blank uses the default local socket.',
              'Socket URI',
            )}
          />
        </Grid>
        <Grid size={{ xs: 12, sm: 4 }}>
          <ManagedTextField
            label="Network name"
            size="small"
            fullWidth
            value={d.networkName}
            onChange={(e) => set('networkName', e.target.value)}
            slotProps={helpInput(
              'Docker network the workload containers join so they can reach the backend and each other. Blank uses the network reeve-workloads.',
              'Network name',
            )}
          />
        </Grid>
        <Grid size={{ xs: 12, sm: 4 }}>
          <ManagedTextField
            label="Volume name prefix"
            size="small"
            fullWidth
            value={d.volumeNamePrefix}
            onChange={(e) => set('volumeNamePrefix', e.target.value)}
            slotProps={helpInput(
              'Prefix for the named Docker volumes created to hold workload data — keeps Reeve-managed volumes grouped and identifiable.',
              'Volume name prefix',
            )}
          />
        </Grid>
        <Grid size={{ xs: 12 }}>
          <ManagedTextField
            label="Gateway URL"
            size="small"
            fullWidth
            placeholder="ws://reeve-backend:8080"
            value={draft.docker.gatewayUrl}
            onChange={(e) => updateDraft((c) => ({ ...c, docker: { ...c.docker, gatewayUrl: e.target.value } }))}
            helperText="Leave blank for the Compose stack. Set it when the containers reach the backend at another address."
            slotProps={helpInput(
              'The base WebSocket URL a docker-hosted sidecar connects back to (scheme + host[:port], no path; the /ws/workloads/{id} path is appended for you). For a hostNetwork sidecar this may be a host-loopback address (e.g. ws://127.0.0.1:8080); otherwise use an address reachable from inside the Docker workload network. Blank uses the external gateway URL of the Manual provider, or else ws://reeve-backend:8080, the name of the Compose backend on the workload network.',
              'Gateway URL',
            )}
          />
        </Grid>
      </Grid>

      <Typography variant="body2" sx={{ fontWeight: 600, mt: 2, mb: 1 }}>
        Registry credentials
        {hasStoredCredentialCount > 0 && !readOnly && (
          <Typography component="span" variant="caption" color="textSecondary" sx={{ ml: 1 }}>
            (stored secrets are masked — leave a masked token to keep it)
          </Typography>
        )}
      </Typography>
      <Stack spacing={1.5}>
        {readOnly && d.registryCredentials.length === 0 && <NoneDeclared />}
        {d.registryCredentials.map((cred, index) => (
          <Grid container spacing={1} key={index} sx={{ alignItems: 'center' }}>
            <Grid size={{ xs: 12, sm: 3 }}>
              <ManagedTextField
                label="Host pattern"
                size="small"
                fullWidth
                value={cred.hostPattern}
                onChange={(e) => {
                  const next = [...d.registryCredentials]
                  const hostChanged = cred.tokenMasked && e.target.value !== cred.hostPattern
                  next[index] = hostChanged
                    ? { ...cred, hostPattern: e.target.value, token: '', tokenMasked: false, serverMask: undefined }
                    : { ...cred, hostPattern: e.target.value }
                  setCredentials(next)
                }}
              />
            </Grid>
            <Grid size={{ xs: 12, sm: 3 }}>
              <ManagedTextField
                label="Username"
                size="small"
                fullWidth
                value={cred.username}
                onChange={(e) => {
                  const next = [...d.registryCredentials]
                  next[index] = { ...cred, username: e.target.value }
                  setCredentials(next)
                }}
              />
            </Grid>
            <Grid size={{ xs: 12, sm: 4 }}>
              {managedSecretFor(secrets, `Docker:RegistryCredentials:${index}:Token`) ? (
                <ManagedSecretValue
                  secret={managedSecretFor(secrets, `Docker:RegistryCredentials:${index}:Token`)!}
                  label="Registry token"
                  testId={`managed-secret-registry-token-${index}`}
                />
              ) : (
              <ManagedTextField
                label="Registry token"
                size="small"
                type="password"
                fullWidth
                value={cred.token}
                placeholder={cred.tokenMasked ? '(unchanged)' : undefined}
                autoComplete="new-password"
                onChange={(e) => {
                  const next = [...d.registryCredentials]
                  next[index] = { ...cred, token: e.target.value, tokenMasked: false }
                  setCredentials(next)
                }}
                error={!readOnly && credentialErrors.has(index)}
                helperText={
                  readOnly
                    ? undefined
                    : (credentialErrors.get(index) ?? (cred.tokenMasked ? 'Masked — retype to replace.' : undefined))
                }
                data-testid={`registry-token-${index}`}
              />
              )}
            </Grid>
            {!readOnly && (
              <Grid size={{ xs: 12, sm: 2 }}>
                <IconButton
                  aria-label="Remove registry credential"
                  size="small"
                  onClick={() => setCredentials(d.registryCredentials.filter((_, i) => i !== index))}
                >
                  <DeleteOutlineIcon fontSize="small" />
                </IconButton>
              </Grid>
            )}
          </Grid>
        ))}
        {!readOnly && (
          <Box>
            <Button
              size="small"
              startIcon={<AddIcon />}
              onClick={() =>
                setCredentials([
                  ...d.registryCredentials,
                  { hostPattern: '', username: '', token: '', tokenMasked: false },
                ])
              }
            >
              Add credential
            </Button>
          </Box>
        )}
      </Stack>
    </Box>
  )
}

function ManualFields({
  draft,
  updateDraft,
}: {
  draft: SettingsDraft
  updateDraft: (updater: (current: SettingsDraft) => SettingsDraft) => void
}) {
  return (
    <Box>
      <ManagedTextField
        label="External gateway URL"
        size="small"
        fullWidth
        value={draft.manual.externalGatewayUrl}
        onChange={(e) => updateDraft((c) => ({ ...c, manual: { externalGatewayUrl: e.target.value } }))}
        helperText="Only needed for hand-deployed (Manual) sidecars and the Deployment-artifact panel — the Kubernetes provider derives its own in-cluster URL."
        slotProps={helpInput(
          'The externally-reachable WebSocket base URL a hand-deployed, OUT-OF-CLUSTER sidecar connects back to — e.g. wss://reeve.example.com (scheme + host, no path; the /ws/workloads/{id} path is appended for you). Must NOT be an in-cluster .svc address, since the sidecar runs outside the cluster.',
          'External gateway URL',
        )}
      />
    </Box>
  )
}

function MirrorsFields({
  draft,
  updateDraft,
}: {
  draft: SettingsDraft
  updateDraft: (updater: (current: SettingsDraft) => SettingsDraft) => void
}) {
  const readOnly = useManagedReadOnly()
  function setMirrors(mirrors: SettingsDraft['selection']['mirrors']) {
    updateDraft((c) => ({ ...c, selection: { ...c.selection, mirrors } }))
  }
  return (
    <Box>
      <Stack spacing={1.5}>
        {readOnly && draft.selection.mirrors.length === 0 && <NoneDeclared />}
        {draft.selection.mirrors.map((mirror, index) => (
          <Grid container spacing={1} key={index} sx={{ alignItems: 'center' }}>
            <Grid size={{ xs: 12, sm: 5 }}>
              <ManagedTextField
                label="Match registry"
                size="small"
                fullWidth
                value={mirror.matchRegistry}
                onChange={(e) => {
                  const next = [...draft.selection.mirrors]
                  next[index] = { ...mirror, matchRegistry: e.target.value }
                  setMirrors(next)
                }}
                slotProps={helpInput(
                  'The image registry host to rewrite, e.g. ghcr.io or docker.io. An image from this registry is pulled from the mirror instead (the digest is preserved).',
                  'Match registry',
                )}
              />
            </Grid>
            <Grid size={{ xs: 12, sm: 5 }}>
              <ManagedTextField
                label="Mirror registry"
                size="small"
                fullWidth
                value={mirror.mirrorRegistry}
                onChange={(e) => {
                  const next = [...draft.selection.mirrors]
                  next[index] = { ...mirror, mirrorRegistry: e.target.value }
                  setMirrors(next)
                }}
                slotProps={helpInput(
                  'The replacement registry host images are pulled from instead — e.g. an air-gapped or caching mirror. The @sha256 digest is unchanged, so the exact same image is fetched.',
                  'Mirror registry',
                )}
              />
            </Grid>
            {!readOnly && (
              <Grid size={{ xs: 12, sm: 2 }}>
                <IconButton
                  aria-label="Remove registry mirror"
                  size="small"
                  onClick={() => setMirrors(draft.selection.mirrors.filter((_, i) => i !== index))}
                >
                  <DeleteOutlineIcon fontSize="small" />
                </IconButton>
              </Grid>
            )}
          </Grid>
        ))}
        {!readOnly && (
          <Box>
            <Button
              size="small"
              startIcon={<AddIcon />}
              onClick={() => setMirrors([...draft.selection.mirrors, { matchRegistry: '', mirrorRegistry: '' }])}
            >
              Add mirror
            </Button>
          </Box>
        )}
      </Stack>
    </Box>
  )
}

function NoneDeclared() {
  return (
    <Typography variant="body2" color="textSecondary">
      None declared.
    </Typography>
  )
}

function SectionFailureAlerts({
  failure,
  providers,
  hideValidation = false,
}: {
  failure: SectionFailure | null
  providers: WorkloadProviderInfo[]
  hideValidation?: boolean
}) {
  if (!failure) {
    return null
  }
  if (failure.refusal) {
    return failure.refusal.code === 'provider_in_use' ? (
      <ProviderInUsePanel refusal={failure.refusal} providers={providers} />
    ) : (
      <ProviderSwitchBlockedPanel refusal={failure.refusal} providers={providers} />
    )
  }
  if (failure.validation && hideValidation) {
    return null
  }
  return (
    <Alert severity="error" role="alert" sx={{ mb: 1.5 }}>
      {failure.message}
    </Alert>
  )
}

function ProviderSwitchBlockedPanel({
  refusal,
  providers,
}: {
  refusal: WorkloadSettingsRefusalResponse
  providers: WorkloadProviderInfo[]
}) {
  const requested = refusal.requestedProvider
  const target = requested ? providerLabel(requested, providers) : 'the new provider'
  return (
    <Alert severity="warning" role="alert" data-testid="provider-switch-blocked" sx={{ mb: 1.5 }}>
      <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
        Can&apos;t switch from {refusal.currentProvider ? providerLabel(refusal.currentProvider, providers) : 'the current provider'}{' '}
        to {target} yet
      </Typography>
      <Typography variant="body2" sx={{ mb: 0.5 }}>
        There is no in-place provider migration for a managed instance yet. To move each of these to {target},
        uninstall it <strong>with data retention</strong> (its volumes are kept as retained volumes), then reinstall
        it on the new provider and restore that data on the installer&apos;s &ldquo;Restore previous data&rdquo;
        step. Then save this switch again.
      </Typography>
      <Box component="ul" sx={{ pl: 3, m: 0 }}>
        {refusal.blockingInstances.map((inst) => (
          <li key={inst.id}>
            <Typography variant="body2">
              <strong>{inst.workloadId}</strong> — {inst.pluginTypeId}{' '}
              <Typography component="span" variant="caption" color="textSecondary">
                ({inst.id})
              </Typography>
            </Typography>
          </li>
        ))}
      </Box>
    </Alert>
  )
}

function ProviderInUsePanel({
  refusal,
  providers,
}: {
  refusal: WorkloadSettingsRefusalResponse
  providers: WorkloadProviderInfo[]
}) {
  return (
    <Alert severity="warning" role="alert" data-testid="provider-in-use" sx={{ mb: 1.5 }}>
      <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
        Not saved — this provider is still in use
      </Typography>
      <Typography variant="body2" sx={{ mb: 0.5 }}>
        {refusal.message} Uninstall the instances below <strong>with data retention</strong> and remove the retained
        volumes you no longer need, then save again.
      </Typography>
      {refusal.entries.map((entry) => (
        <Box key={entry.provider} sx={{ mt: 1 }} data-testid={`in-use-${entry.provider}`}>
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            {providerLabel(entry.provider, providers)} — {entry.reason}
          </Typography>
          <Box component="ul" sx={{ pl: 3, m: 0 }}>
            {entry.instances.map((inst) => (
              <li key={inst.id}>
                <Typography variant="body2">
                  Instance <strong>{inst.workloadId}</strong> — {inst.pluginTypeId}{' '}
                  <Typography component="span" variant="caption" color="textSecondary">
                    ({inst.id})
                  </Typography>
                </Typography>
              </li>
            ))}
            {entry.volumes.map((vol) => (
              <li key={vol.id}>
                <Typography variant="body2">
                  Retained volume <strong>{vol.volumeId}</strong> — {vol.workloadId}, {vol.pluginTypeId}{' '}
                  <Typography component="span" variant="caption" color="textSecondary">
                    ({vol.id})
                  </Typography>
                </Typography>
              </li>
            ))}
          </Box>
        </Box>
      ))}
    </Alert>
  )
}
