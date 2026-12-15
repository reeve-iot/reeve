import { useMemo, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControlLabel from '@mui/material/FormControlLabel'
import LinearProgress from '@mui/material/LinearProgress'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import {
  type CreatePluginInstanceRequest,
  type InstallPluginFromRepositoryRequest,
  type PluginUpdateAnomaly,
} from '../../contracts/generated/plugins'
import {
  manifestRequestedDeviceTypes,
  manifestRequestedHosts,
  manifestRequestedPermissions,
  manifestSdkFloor,
  type PluginManifest,
} from '../../contracts/pluginRepositoryContracts'
import { PluginInstallAnomalyModal } from './PluginInstallAnomalyModal'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import { defaultGrantedCodes, mergeUpdateGrant } from './pluginUpdateGrant'
import { useCurrentPluginGrant } from './useUpdateDiff'
import { PluginConfigFields } from './PluginConfigFields'
import { configHostFieldErrors, serverRefusedFields } from './pluginConfigHosts'
import { usePluginConfigFields } from './usePluginConfigFields'
import { getInitialConfig } from './pluginConfigInitial'
import { UpdateIdentityHeader } from './UpdateIdentityHeader'
import { SourceSwitchNotice } from './SourceSwitchNotice'
import { PoolPicker } from './PoolPicker'
import { usePoolPlacement } from './usePoolPlacement'
import { confirmationAnomaliesOf, isRequiresConfirmationError, reportInstallOutcome } from './pluginInstallOutcome'
import {
  instanceOf,
  manifestConfigSchema,
  resolveInstallIdentity,
  type PluginInstallDialogProps,
} from './pluginInstallShared'

interface SetupNotice {
  version: string
  seenInstalled: boolean
}

function setupNoticeAfterInstalledChange(
  notice: SetupNotice | null,
  installedVersion: string | null | undefined,
): SetupNotice | null | undefined {
  if (notice && installedVersion === notice.version) return { ...notice, seenInstalled: true }
  if (notice?.seenInstalled) return null
  return undefined
}

function hostSdkVersionWhenFloored(
  manifest: PluginManifest | null,
  sdkFloor: string | null,
  readHostSdkVersion: () => string | undefined,
): string | undefined {
  return manifest && sdkFloor ? readHostSdkVersion() : undefined
}

function renderVersionSummary({ version, manifest, sdkFloor, hostSdkVersion, sha256 }: {
  version: string
  manifest: PluginManifest | null
  sdkFloor: string | null
  hostSdkVersion: string | undefined
  sha256: string | undefined | null
}) {
  return (
    <>
              <Box>
                <Typography variant="subtitle2" color="textSecondary">Version</Typography>
                <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{version}</Typography>
              </Box>
              {manifest && (
                <>
                  <Box>
                    <Typography variant="subtitle2" color="textSecondary">Plugin type</Typography>
                    <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{manifest.pluginTypeId}</Typography>
                  </Box>
                  {sdkFloor && (
                    <Box>
                      <Typography variant="subtitle2" color="textSecondary">Minimum Reeve SDK</Typography>
                      <Typography variant="body2" data-testid="plugin-install-sdk-floor">
                        {sdkFloor}
                        {hostSdkVersion !== undefined ? ` (this Reeve provides SDK ${hostSdkVersion})` : ''}
                      </Typography>
                    </Box>
                  )}
                  {manifest.capabilities && manifest.capabilities.length > 0 && (
                    <Box>
                      <Typography variant="subtitle2" color="textSecondary" gutterBottom>Declared capabilities</Typography>
                      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                        {manifest.capabilities.map((c) => (
                          <Chip key={c} size="small" label={c} />
                        ))}
                      </Stack>
                    </Box>
                  )}
                </>
              )}
              {sha256 && (
                <Box>
                  <Typography variant="subtitle2" color="textSecondary">SHA-256</Typography>
                  <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>{sha256}</Typography>
                </Box>
              )}
    </>
  )
}

function renderIdentitySection(props: {
  isUpdate: boolean
  createsFirstInstance: boolean
  canSetUpInstanceHere: boolean
  updateForInstanceName: string | null | undefined
  currentVersion: string | null | undefined
  version: string
  manifest: PluginManifest | null
  displayName: string
  isEnabled: boolean
  onDisplayNameChange: (value: string) => void
  onEnabledChange: (value: boolean) => void
}) {
  const {
    isUpdate,
    createsFirstInstance,
    canSetUpInstanceHere,
    updateForInstanceName,
    currentVersion,
    version,
    manifest,
    displayName,
    isEnabled,
    onDisplayNameChange,
    onEnabledChange,
  } = props
  if (isUpdate) {
    return (
            <UpdateIdentityHeader
              instanceName={updateForInstanceName ?? null}
              currentVersion={currentVersion ?? null}
              targetVersion={version}
            />
    )
  }
  if (createsFirstInstance && canSetUpInstanceHere) {
    return (
            <>
              <TextField
                label="Instance display name"
                value={displayName}
                onChange={(e) => onDisplayNameChange(e.target.value)}
                placeholder={manifest?.displayName ?? version}
                slotProps={{ htmlInput: { 'aria-label': 'plugin instance display name' } }}
              />
              <FormControlLabel
                control={
                  <Switch
                    checked={isEnabled}
                    onChange={(_, v) => onEnabledChange(v)}
                    slotProps={{ input: { 'aria-label': 'enable plugin after install' } }}
                  />
                }
                label="Enable immediately after install"
              />
            </>
    )
  }
  return (
            <Alert severity="info" data-testid="install-no-instance-setup-notice">
              <Typography variant="body2" sx={{ fontWeight: 600 }}>
                Instance setup happens after install
              </Typography>
              <Typography variant="caption" color="textSecondary">
                {createsFirstInstance
                  ? 'This release declares no install-time parameters, so an instance cannot be configured here.'
                  : 'This plugin is already installed, so this only changes the version on disk.'}
                {' '}Installing adds the plugin only — it creates no instance — so open Integrations
                afterwards to add an instance, enter its parameters and enable it.
              </Typography>
            </Alert>
  )
}

function renderUpdateStatus(isUpdate: boolean, isPending: boolean, isSuccess: boolean, version: string | null | undefined) {
  if (!isUpdate) return null
  const pending = isPending
  const succeeded = isSuccess
  return (
    <>
    {pending && (
      <Box sx={{ mt: 2 }} data-testid="single-update-running">
        <Typography variant="caption" color="textSecondary">Updating to v{version}…</Typography>
        <LinearProgress sx={{ mt: 0.5 }} />
      </Box>
    )}
    {succeeded && (
      <Alert severity="success" sx={{ mt: 2 }} data-testid="single-update-done">
        Updated to v{version}.
      </Alert>
    )}
    </>
  )
}

export function SingleStageInstallDialog({
  open,
  seedKey,
  repositoryId,
  version,
  sha256,
  title,
  onClose,
  onInstalled,
  manifest,
  target,
  currentVersion,
  installedVersion,
  sourceSwitchFrom = null,
}: PluginInstallDialogProps & { manifest: PluginManifest | null }) {
  const targetInstance = instanceOf(target)
  const updateForInstanceId = targetInstance?.pluginInstanceId
  const isUpdate = targetInstance !== null
  const createsFirstInstance = target.kind === 'install'
  const [displayName, setDisplayName] = useState('')
  const [isEnabled, setIsEnabled] = useState(false)
  const [pendingAnomalies, setPendingAnomalies] = useState<PluginUpdateAnomaly[] | null>(null)
  const [restartSnackbarOpen, setRestartSnackbarOpen] = useState(false)
  const [hostUpgradeReason, setHostUpgradeReason] = useState<string | null>(null)
  const [artifactRejectedReason, setArtifactRejectedReason] = useState<string | null>(null)
  const [setupNotice, setSetupNotice] = useState<SetupNotice | null>(null)
  const [trackedInstalledVersion, setTrackedInstalledVersion] = useState(installedVersion)
  if (installedVersion !== trackedInstalledVersion) {
    setTrackedInstalledVersion(installedVersion)
    const nextNotice = setupNoticeAfterInstalledChange(setupNotice, installedVersion)
    if (nextNotice !== undefined) setSetupNotice(nextNotice)
  }
  const setupSnackbarOpen = setupNotice !== null
  const closeSetupNotice = () => setSetupNotice(null)
  const [instanceFailureReason, setInstanceFailureReason] = useState<string | null>(null)

  const placement = usePoolPlacement(manifest, open, target.kind === 'changeVersion')
  const sdkFloor = useMemo(() => manifestSdkFloor(manifest), [manifest])
  const hostStatus = useQuery({
    queryKey: queryKeys.systemStatus,
    queryFn: ({ signal }) => apiClient.system.getStatus(signal),
    enabled: open && sdkFloor !== null,
    retry: false,
  })
  const requested = useMemo(() => manifestRequestedPermissions(manifest), [manifest])
  const requestedTypes = useMemo(() => manifestRequestedDeviceTypes(manifest), [manifest])
  const requestedHosts = useMemo(() => manifestRequestedHosts(manifest), [manifest])
  const configFields = useMemo(() => manifestConfigSchema(manifest), [manifest])
  const canSetUpInstanceHere = configFields.length > 0
  const labelFields = usePluginConfigFields(manifest?.pluginTypeId, manifest, requestedHosts)
  const [revealConfigErrors, setRevealConfigErrors] = useState(false)
  const currentGrant = useCurrentPluginGrant(manifest?.pluginTypeId ?? undefined, open && isUpdate)
  const [grantedCodes, setGrantedCodes] = useState<string[]>([])
  const [grantedTypes, setGrantedTypes] = useState<string[]>([])
  const [grantedHosts, setGrantedHosts] = useState<string[]>([])
  const [config, setConfig] = useState<Record<string, string>>({})
  const [configDirty, setConfigDirty] = useState(false)
  const [seededKey, setSeededKey] = useState<string | null>(null)
  if (open && seedKey !== seededKey) {
    setSeededKey(seedKey)
    setGrantedCodes(defaultGrantedCodes(requested))
    setGrantedTypes(requestedTypes)
    setGrantedHosts(requestedHosts)
    setConfig(getInitialConfig(configFields))
    setConfigDirty(false)
    setRevealConfigErrors(false)
  }
  if (!open && seededKey !== null) {
    setSeededKey(null)
    setDisplayName('')
    setIsEnabled(false)
    setConfigDirty(false)
    setPendingAnomalies(null)
  }

  function handleConfigChange(fieldName: string, value: string) {
    setConfig((current) => ({ ...current, [fieldName]: value }))
    setConfigDirty(true)
  }

  function identityOf() {
    return resolveInstallIdentity({
      target,
      displayName,
      isEnabled,
      manifest,
      version: version!,
      configFieldCount: configFields.length,
      configDirty,
    })
  }

  function buildReq(acknowledgedAnomalies?: string[]): InstallPluginFromRepositoryRequest {
    const identity = identityOf()
    const grant = isUpdate
      ? mergeUpdateGrant(
          currentGrant.grant.grantedCodes,
          currentGrant.grant.grantedDeviceTypes,
          currentGrant.grant.grantedHosts,
          { grantedCodes, grantedDeviceTypes: grantedTypes, grantedHosts },
          requested.map((r) => r.code),
          requestedTypes,
          requestedHosts,
        )
      : { grantedCodes, grantedDeviceTypes: grantedTypes, grantedHosts }
    return {
      version: version!,
      displayName: identity.displayName,
      ...(updateForInstanceId ? { instanceId: updateForInstanceId } : {}),
      isEnabled: identity.isEnabled,
      grantedPermissions: grant.grantedCodes,
      grantedDeviceTypes: grant.grantedDeviceTypes,
      grantedHosts: grant.grantedHosts,
      ...(identity.includeConfig ? { config } : {}),
      ...(placement.poolId !== undefined ? { poolId: placement.poolId } : {}),
      ...(acknowledgedAnomalies !== undefined ? { acknowledgedAnomalies } : {}),
    }
  }

  function isCurrentRun(runSeedKey: string | null): boolean {
    return seedKey === null || runSeedKey === seedKey
  }

  const createInstanceMutation = useMutation({
    mutationFn: (run: { seedKey: string | null; payload: CreatePluginInstanceRequest }) =>
      apiClient.plugins.createInstance(run.payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginNavigation })
    },
    onError: (error: unknown, run) => {
      if (!isCurrentRun(run.seedKey)) return
      setInstanceFailureReason(error instanceof Error ? error.message : 'The server rejected it.')
    },
  })

  const installMutation = useMutation({
    mutationFn: (run: { seedKey: string | null; request: InstallPluginFromRepositoryRequest }) =>
      apiClient.pluginRepositories.install(repositoryId, run.request),
    onSuccess: (data, run) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      onInstalled?.(data)
      reportInstallOutcome(data, { setHostUpgradeReason, setArtifactRejectedReason, setRestartSnackbarOpen })
      if (!isUpdate && !(createsFirstInstance && canSetUpInstanceHere)) {
        setSetupNotice({ version: data.version, seenInstalled: installedVersion === data.version })
      }
      if (createsFirstInstance && canSetUpInstanceHere) {
        createInstanceMutation.mutate({
          seedKey: run.seedKey,
          payload: {
            pluginTypeId: data.pluginTypeId,
            displayName: identityOf().displayName,
            isEnabled,
            config,
          },
        })
      }
      if (!isUpdate) onClose()
    },
    onError: (error: unknown) => {
      const anomalies = confirmationAnomaliesOf(error)
      if (anomalies !== null) setPendingAnomalies(anomalies)
    },
  })

  function handleSubmit() {
    if (!version) return
    const sendsConfig = identityOf().includeConfig || (createsFirstInstance && canSetUpInstanceHere)
    if (sendsConfig && Object.keys(configHostFieldErrors(requestedHosts, config)).length > 0) {
      setRevealConfigErrors(true)
      return
    }
    installMutation.mutate({ seedKey, request: buildReq() })
  }

  const serverInvalidFields = serverRefusedFields(installMutation.error, installMutation.variables?.request.config, config)

  const errorMessage =
    installMutation.error instanceof Error && pendingAnomalies === null &&
    !isRequiresConfirmationError(installMutation.error)
      ? installMutation.error.message
      : null

  return (
    <>
      <Dialog open={open} onClose={onClose} fullWidth maxWidth="sm">
        <DialogTitle>{title ?? 'Install plugin from release'}</DialogTitle>
        <DialogContent>
          {sourceSwitchFrom && <SourceSwitchNotice fromSlug={sourceSwitchFrom} version={version} />}
          {version && (
            <Stack spacing={2} sx={{ pt: 1 }}>
              {renderVersionSummary({ version, manifest, sdkFloor, hostSdkVersion: hostSdkVersionWhenFloored(manifest, sdkFloor, () => hostStatus.data?.sdkVersion), sha256 })}
              {renderIdentitySection({
                isUpdate,
                createsFirstInstance,
                canSetUpInstanceHere,
                updateForInstanceName: targetInstance?.displayName,
                currentVersion,
                version,
                manifest,
                displayName,
                isEnabled,
                onDisplayNameChange: setDisplayName,
                onEnabledChange: setIsEnabled,
              })}
              <PoolPicker placement={placement} disabled={installMutation.isPending} />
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
                  disabled={installMutation.isPending}
                  configFields={labelFields}
                />
              </Box>
              {configFields.length > 0 && (
                <Box data-testid="install-config-section">
                  <Typography variant="subtitle2" color="textSecondary" gutterBottom>
                    Configuration
                  </Typography>
                  <Stack spacing={2}>
                    <PluginConfigFields
                      fields={configFields}
                      config={config}
                      onChange={handleConfigChange}
                      disabled={installMutation.isPending}
                      hostTokens={requestedHosts}
                      invalidFields={serverInvalidFields}
                      revealErrors={revealConfigErrors}
                    />
                  </Stack>
                </Box>
              )}
              {errorMessage && (
                <Alert severity="error" role="alert">
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>Install failed</Typography>
                  <Typography variant="caption" color="textSecondary">{errorMessage}</Typography>
                </Alert>
              )}
            </Stack>
          )}
          {renderUpdateStatus(isUpdate, installMutation.isPending, installMutation.isSuccess, version)}
        </DialogContent>
        <DialogActions>
          <Button onClick={onClose} disabled={installMutation.isPending}>
            {isUpdate && installMutation.isSuccess ? 'Close' : 'Cancel'}
          </Button>
          {!(isUpdate && installMutation.isSuccess) && (
            <Button
              variant="contained"
              onClick={handleSubmit}
              disabled={installMutation.isPending || !version || placement.blocked || (isUpdate && !currentGrant.isSuccess)}
              title={placement.blockedTitle}
              data-testid="install-submit"
            >
              {installMutation.isPending ? 'Installing...' : 'Install'}
            </Button>
          )}
        </DialogActions>
      </Dialog>

      <PluginInstallAnomalyModal
        open={pendingAnomalies !== null}
        anomalies={pendingAnomalies ?? []}
        busy={installMutation.isPending}
        configFields={labelFields}
        onClose={() => setPendingAnomalies(null)}
        onConfirm={(codes) => {
          setPendingAnomalies(null)
          installMutation.mutate({ seedKey, request: buildReq(codes) })
        }}
      />

      <Snackbar
        open={setupSnackbarOpen}
        autoHideDuration={null}
        onClose={(_event, reason) => {
          if (reason !== 'clickaway') closeSetupNotice()
        }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="info"
          onClose={closeSetupNotice}
          data-testid="install-configure-instance-snackbar"
          action={
            <Button size="small" href="/app/admin/plugins" onClick={closeSetupNotice}>
              Open Integrations
            </Button>
          }
        >
          Installed, but no instance was created — add one in Integrations to finish setup.
        </Alert>
      </Snackbar>

      <Snackbar
        open={instanceFailureReason !== null}
        onClose={(_event, reason) => {
          if (reason !== 'clickaway') setInstanceFailureReason(null)
        }}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert
          severity="warning"
          onClose={() => setInstanceFailureReason(null)}
          data-testid="install-instance-not-created-snackbar"
          action={
            <Button size="small" href="/app/admin/plugins" onClick={() => setInstanceFailureReason(null)}>
              Open Integrations
            </Button>
          }
        >
          Installed, but the instance was not created — {instanceFailureReason} The plugin is installed; add
          its instance in Integrations to finish.
        </Alert>
      </Snackbar>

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
