import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { Link as RouterLink, useNavigate, useParams, useSearchParams, type NavigateFunction, type SetURLSearchParams } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import LinearProgress from '@mui/material/LinearProgress'
import Link from '@mui/material/Link'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import Tab from '@mui/material/Tab'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Tabs from '@mui/material/Tabs'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import {
  type AutoUpdateSubscription,
  type PluginMarketplaceDetail,
  type PluginMarketplaceInstance,
  type PluginPermissionsResponse,
  type PluginUpdateAnomaly,
} from '../../contracts/generated/plugins'
import type { PluginAutoUpdateMode } from '../../contracts/pluginMarketplaceContracts'
import {
  manifestRequestedDeviceTypes,
  manifestRequestedHosts,
  manifestRequestedPermissions,
  type PluginManifest,
} from '../../contracts/pluginRepositoryContracts'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { ANOMALY_CODE_LABELS, deviceTypeChoiceText, hostHoldText, pythonHoldText } from './pluginAnomalyLabels'
import { confirmationAnomaliesOf, reportInstallOutcome } from './pluginInstallOutcome'
import { PluginAnomalyValueChange } from './PluginAnomalyValueChange'
import { usePluginConfigFields } from './usePluginConfigFields'
import { pluginSignatureChip, pluginSignatureChipHref } from './pluginSignatureChip'
import { PluginAdditionalAsksDialog } from './PluginAdditionalAsksDialog'
import { PluginInstallAnomalyModal } from './PluginInstallAnomalyModal'
import { PluginInstallDialog } from './PluginInstallDialog'
import { installTargetOf, parseManifest } from './pluginInstallShared'
import { NoPluginPoolNotice } from './NoPluginPoolNotice'
import { usePluginPoolList } from './usePluginPoolList'
import { PythonRefusalNotice } from './PythonRefusalNotice'
import { usePoolPlacement } from './usePoolPlacement'
import { useReleasePython } from './useReleasePython'
import { PluginUninstallDialog } from './PluginUninstallDialog'
import { pluginRunsPath } from './workflows/executions/pluginRuns'
import { PluginOperationLine } from './PluginOperationLine'
import { PLUGIN_OPERATION_RUNNING_TITLE, isPluginOperationOpen, usePluginOperations } from './usePluginOperations'
import { PluginUpdateProgressAffordance } from './PluginUpdateProgressAffordance'
import { PluginVersionsSection } from './PluginVersionsSection'
import WorkloadUpdateFlowDialog from '../workloads/update/WorkloadUpdateFlowDialog'
import { useWorkloadRealtimeSync } from '../workloads/useWorkloadRealtimeSync'
import { DeploymentSection } from '../workloads/deployment/DeploymentBadge'
import { WorkloadConsentRenewalNotice } from '../workloads/deployment/WorkloadConsentRenewalNotice'
import { additionalUpdateAsks, mergeUpdateGrant } from './pluginUpdateGrant'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'
import { pluralize } from '../../lib/plural'
import { isPluginUpdateAvailable } from './pluginUpdateAvailable'

const AUTO_UPDATE_OPTIONS: { value: PluginAutoUpdateMode; label: string; description: string }[] = [
  { value: 'None', label: 'Off', description: 'Manual updates only.' },
  { value: 'FollowLatestPatch', label: 'Follow patch', description: 'Auto-install upstream patch releases (same major.minor).' },
  { value: 'FollowLatestMinor', label: 'Follow minor', description: 'Auto-install upstream minor releases (same major).' },
]

function renderDetailGuard(
  repositoryId: string,
  detailQuery: { isLoading: boolean; error: unknown; data: PluginMarketplaceDetail | null | undefined },
  navigate: NavigateFunction,
) {
  if (!repositoryId) {
    return <Alert severity="error" role="alert">Missing repository id.</Alert>
  }
  if (detailQuery.isLoading) {
    return <Box sx={{ p: 3, display: 'flex', justifyContent: 'center' }}><CircularProgress /></Box>
  }
  if (detailQuery.error) {
    return <Box sx={{ p: 3 }}><Alert severity="error" role="alert">{(detailQuery.error as Error).message}</Alert></Box>
  }
  if (!detailQuery.data) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="info">No releases cached for this repository.</Alert>
        <Button sx={{ mt: 2 }} onClick={() => navigate('/app/admin/plugin-marketplace')} variant="outlined">
          Back to marketplace
        </Button>
      </Box>
    )
  }
  return null
}

function renderConsentRenewal(installedTypeId: string | null, canManage: boolean, detail: PluginMarketplaceDetail) {
  return installedTypeId && canManage && detail.deployment?.hasDeployment ? (
    <WorkloadConsentRenewalNotice pluginTypeId={installedTypeId} />
  ) : undefined
}

function authorSubtitle(author: string | null | undefined): string | undefined {
  return author ? `by ${author}` : undefined
}

function parseLatestManifest(manifestJson: string): { latestManifest: PluginManifest | null; manifestParseOk: boolean } {
  try {
    return { latestManifest: JSON.parse(manifestJson) as PluginManifest, manifestParseOk: true }
  } catch {
    return { latestManifest: null, manifestParseOk: false }
  }
}

function changeTitleOf(canManage: boolean, pluginInstallOn: boolean): string | undefined {
  if (!canManage) return 'Requires integrations.manage'
  return pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE
}

function isAutoInstallRequested(searchParams: URLSearchParams, mayInstall: boolean, notDismissed: boolean): boolean {
  return searchParams.get('install') === '1' && mayInstall && notDismissed
}

function removeSearchParamIfPresent(searchParams: URLSearchParams, setSearchParams: SetURLSearchParams, key: string) {
  if (searchParams.get(key)) {
    removeSearchParam(searchParams, setSearchParams, key)
  }
}

function removeSearchParam(searchParams: URLSearchParams, setSearchParams: SetURLSearchParams, key: string) {
  const next = new URLSearchParams(searchParams)
  next.delete(key)
  setSearchParams(next, { replace: true })
}

function renderSignatureChip(signatureStatus: PluginMarketplaceDetail['signatureStatus'], repositoryId: string) {
  const sigHref = pluginSignatureChipHref(signatureStatus, repositoryId)
  return (
    <Chip
      size="small"
      label={pluginSignatureChip(signatureStatus).label}
      color={pluginSignatureChip(signatureStatus).color}
      variant="outlined"
      title={pluginSignatureChip(signatureStatus).title}
      {...(sigHref ? { component: RouterLink, to: sigHref, clickable: true } : {})}
    />
  )
}

function renderDetailTab(tab: number, detail: PluginMarketplaceDetail) {
  return (
    <>
      {tab === 0 && <OverviewTab description={detail.description ?? ''} readmeUrl={detail.readmeUrl ?? null} />}
      {tab === 1 && <VersionsTab releases={detail.releases} />}
      {tab === 2 && <ScreenshotsTab urls={detail.screenshotUrls} />}
      {tab === 3 && <ManifestTab json={detail.manifestJson} />}
    </>
  )
}

interface InstallPanelProps {
  switchFrom: PluginMarketplaceDetail['installedFrom'] | null
  latestVersion: string
  canChange: boolean
  canManage: boolean
  changeTitle: string | undefined
  pythonRefusal: string | null
  onInstall: () => void
}

function renderInstallPanel({ switchFrom, latestVersion, canChange, canManage, changeTitle, pythonRefusal, onInstall }: InstallPanelProps) {
  return (
    <>
              <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>
                {switchFrom ? 'Switch source' : 'Install'}
              </Typography>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
                {switchFrom
                  ? `Installed from ${switchFrom.slug} (v${switchFrom.installedVersion}). Installing from this repository moves the plugin and its instances to it.`
                  : "Add this plugin to your hub. You'll review the access it requests before it runs."}
              </Typography>
              <Button
                fullWidth
                variant="contained"
                disabled={!canChange || pythonRefusal !== null}
                onClick={onInstall}
                title={changeTitle ?? pythonRefusal ?? undefined}
                data-testid={switchFrom ? 'switch-source' : undefined}
              >
                {switchFrom ? 'Switch source to this repository' : 'Install'}
              </Button>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
                {canChange
                  ? `Installs the latest version (v${latestVersion}).`
                  : canManage ? changeTitle : 'Requires the integrations.manage permission.'}
              </Typography>
              {pythonRefusal && <PythonRefusalNotice refusal={pythonRefusal} sx={{ mt: 1 }} />}
    </>
  )
}

interface InstalledPanelContext {
  installedTypeId: string | null
  hasInstances: boolean
  latestManifest: PluginManifest | null
  deploymentBearing: boolean
  canChange: boolean
  canManage: boolean
  canViewRuns: boolean
  changeTitle: string | undefined
  updateBlockedTitle: string | undefined
  operationRunning: boolean
  autoOpenUpdate: (instanceId: string | null) => boolean
  onUpdateDialogClosed: () => void
  onUninstall: (pluginTypeId: string) => void
}

function renderInstalledPanel(detail: PluginMarketplaceDetail, context: InstalledPanelContext) {
  const { installedTypeId, hasInstances, latestManifest, deploymentBearing } = context
  return (
    <>
              <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Auto-update</Typography>
              <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
                One subscription per plugin. Default is off.
              </Typography>
              {installedTypeId === null ? (
                <Typography variant="body2" color="textSecondary">
                  This release&apos;s manifest does not name a plugin type, so its update controls cannot be
                  addressed here.
                </Typography>
              ) : (
                <Stack spacing={2}>
                  {(hasInstances ? detail.installedInstances : [null]).map((instance) => (
                    <InstalledInstanceRow
                      key={instance?.pluginInstanceId ?? installedTypeId}
                      repositoryId={detail.repositoryId}
                      instance={instance}
                      pluginTypeId={installedTypeId}
                      autoUpdateMode={detail.autoUpdateMode}
                      installedVersion={detail.installedVersion ?? null}
                      canManage={context.canChange}
                      updateBlockedTitle={context.updateBlockedTitle}
                      operationRunning={context.operationRunning}
                      latestVersion={detail.latestVersion}
                      latestManifest={latestManifest}
                      latestManifestJson={detail.manifestJson}
                      deploymentBearing={deploymentBearing}
                      autoOpenUpdate={context.autoOpenUpdate(instance?.pluginInstanceId ?? null)}
                      onUpdateDialogClosed={context.onUpdateDialogClosed}
                    />
                  ))}
                </Stack>
              )}
              {installedTypeId && context.canViewRuns && (
                <>
                  <Divider sx={{ my: 2 }} />
                  <Link component={RouterLink} to={pluginRunsPath(installedTypeId)} data-testid="plugin-runs-link">
                    Runs that use this plugin
                  </Link>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                    Live workflow runs that use its blocks, with Cancel.
                  </Typography>
                </>
              )}
              {installedTypeId && (
                <>
                  <Divider sx={{ my: 2 }} />
                  <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>Remove</Typography>
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
                    Uninstalling deletes the plugin&apos;s files from this deployment and drops the access you
                    granted it. Its instances have to be deleted first.
                  </Typography>
                  <Button
                    size="small"
                    variant="outlined"
                    color="error"
                    data-testid="uninstall-type"
                    disabled={!context.canChange || context.operationRunning}
                    title={context.changeTitle ?? (context.operationRunning ? PLUGIN_OPERATION_RUNNING_TITLE : undefined)}
                    onClick={() => context.onUninstall(installedTypeId)}
                  >
                    Uninstall
                  </Button>
                </>
              )}
    </>
  )
}

function changeAccessOf(canManage: boolean, pluginInstallOn: boolean, installBlockedReason: string | undefined) {
  const canChange = canManage && pluginInstallOn
  const changeTitle = changeTitleOf(canManage, pluginInstallOn)
  return { canChange, changeTitle, installTitle: canChange ? (installBlockedReason ?? changeTitle) : changeTitle }
}

function installStateOf(detail: PluginMarketplaceDetail) {
  const notInstalled = !detail.isInstalled
  const manifestTypeId = pluginTypeIdOf(detail.manifestJson)
  return {
    notInstalled,
    switchFrom: notInstalled ? (detail.installedFrom ?? null) : null,
    manifestTypeId,
    installedTypeId: notInstalled ? null : manifestTypeId,
  }
}

interface DialogRequestInputs {
  searchParams: URLSearchParams
  repositoryId: string
  canInstall: boolean
  notInstalled: boolean
  dismissedFor: string | null
  manualInstallFor: string | null
  installSessionFor: string | null
}

function dialogRequestsOf(inputs: DialogRequestInputs) {
  const { searchParams, repositoryId, canInstall, notInstalled } = inputs
  const autoInstall = isAutoInstallRequested(searchParams, canInstall && notInstalled, inputs.dismissedFor !== repositoryId)
  const updateRequested = searchParams.get('update') === '1'
  return {
    autoInstall,
    installOpen: inputs.manualInstallFor === repositoryId || autoInstall || inputs.installSessionFor === repositoryId,
    autoUpdate: updateRequested && canInstall && !notInstalled,
    dropUpdateRequest: updateRequested && notInstalled,
  }
}

export function PluginMarketplaceDetailPage() {
  const navigate = useNavigate()
  const { id } = useParams<{ id: string }>()
  const repositoryId = id ?? ''
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const poolList = usePluginPoolList(canManage)
  const { canChange, changeTitle, installTitle } = changeAccessOf(canManage, pluginInstallOn, poolList.installBlockedReason)
  const canInstall = canChange && !poolList.installBlocked
  const canViewRuns = permissions.includes('audit.view')
  const canView = useCanViewIntegrations()
  const operationOf = usePluginOperations(canView)

  const detailQuery = useQuery({
    queryKey: queryKeys.pluginMarketplaceDetail(repositoryId),
    queryFn: ({ signal }) => apiClient.pluginMarketplace.detail(repositoryId, signal),
    enabled: Boolean(repositoryId),
  })

  const [tab, setTab] = useState(0)
  const [manualInstallFor, setManualInstallFor] = useState<string | null>(null)
  const [dismissedFor, setDismissedFor] = useState<string | null>(null)
  const [installSessionFor, setInstallSessionFor] = useState<string | null>(null)
  const [updateSessionFor, setUpdateSessionFor] = useState<string | null>(null)
  const [uninstallFor, setUninstallFor] = useState<string | null>(null)
  const [searchParams, setSearchParams] = useSearchParams()

  useWorkloadRealtimeSync()

  const latestPython = useReleasePython(
    { repositoryId, version: detailQuery.data?.latestVersion ?? null },
    parseManifest(detailQuery.data?.manifestJson ?? null),
    canManage,
  )

  const guard = renderDetailGuard(repositoryId, detailQuery, navigate)
  const detail = detailQuery.data
  if (guard || !detail) return guard

  const { notInstalled, switchFrom, manifestTypeId, installedTypeId } = installStateOf(detail)
  const operation = operationOf(manifestTypeId)
  const operationRunning = isPluginOperationOpen(operation)
  const operationTitle = operationRunning ? PLUGIN_OPERATION_RUNNING_TITLE : undefined
  const hasInstances = detail.installedInstances.length > 0
  const { autoInstall, installOpen, autoUpdate, dropUpdateRequest } = dialogRequestsOf({
    searchParams,
    repositoryId,
    canInstall,
    notInstalled,
    dismissedFor,
    manualInstallFor,
    installSessionFor,
  })
  if (autoInstall && installSessionFor !== repositoryId) {
    setInstallSessionFor(repositoryId)
  }
  if (autoUpdate && updateSessionFor !== repositoryId) {
    setUpdateSessionFor(repositoryId)
  }
  if (dropUpdateRequest) {
    removeSearchParam(searchParams, setSearchParams, 'update')
  }
  const firstInstanceId = detail.installedInstances[0]?.pluginInstanceId ?? null
  const { latestManifest, manifestParseOk } = parseLatestManifest(detail.manifestJson)
  const deploymentBearing = !manifestParseOk || manifestIsDeploymentBearing(latestManifest)

  return (
    <Box sx={{ p: 3 }}>
      <Link component={RouterLink} to="/app/admin/plugin-marketplace" sx={{ mb: 2, display: 'inline-block' }}>
        ← Back to marketplace
      </Link>
      {pluginInstallOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
      {(poolList.noPool || poolList.failed) && <NoPluginPoolNotice sx={{ mb: 2 }} failed={poolList.failed} />}
      <PluginOperationLine operation={operation} instanceId={firstInstanceId} sx={{ mb: 2 }} />
      <Stack direction={{ xs: 'column', md: 'row' }} spacing={3} sx={{ alignItems: 'flex-start' }}>
        <Box sx={{ flex: 1, minWidth: 0, maxWidth: '100%' }}>
          <Box sx={{ mb: 1 }}>
            <PageHeader title={detail.displayName} subtitle={authorSubtitle(detail.author)} />
          </Box>
          <Stack direction="row" spacing={1} sx={{ mt: 1, mb: 2 }}>
            <Chip size="small" label={`v${detail.latestVersion}`} variant="outlined" />
            {renderSignatureChip(detail.signatureStatus, detail.repositoryId)}
            <Chip size="small" label={pluralize(detail.installCount, 'install')} variant="outlined" />
            {detail.capabilities.map((cap) => (
              <Chip key={cap} size="small" label={cap} />
            ))}
          </Stack>

          <DeploymentSection deployment={detail.deployment} />

          {renderConsentRenewal(installedTypeId, canManage, detail)}

          <Tabs value={tab} onChange={(_, value) => setTab(value)} variant="scrollable" scrollButtons={false} sx={{ borderBottom: 1, borderColor: 'divider' }}>
            <Tab label="Overview" />
            <Tab label="Versions" />
            <Tab label="Screenshots" />
            <Tab label="Manifest" />
          </Tabs>

          <Box sx={{ mt: 2 }} role="tabpanel">
            {renderDetailTab(tab, detail)}
          </Box>
        </Box>

        <Paper sx={{ p: 2, width: { xs: '100%', md: 320 }, flexShrink: 0 }} elevation={1}>
          {notInstalled
            ? renderInstallPanel({
                switchFrom,
                latestVersion: detail.latestVersion,
                canChange: canInstall && !operationRunning,
                pythonRefusal: latestPython.python?.refusal ?? null,
                canManage,
                changeTitle: installTitle ?? operationTitle,
                onInstall: () => setManualInstallFor(repositoryId),
              })
            : renderInstalledPanel(detail, {
                installedTypeId,
                hasInstances,
                latestManifest,
                deploymentBearing,
                canChange,
                canManage,
                canViewRuns,
                changeTitle,
                updateBlockedTitle: poolList.installBlockedReason,
                operationRunning,
                autoOpenUpdate: (instanceId) =>
                  updateSessionFor === repositoryId && instanceId === firstInstanceId,
                onUpdateDialogClosed: () => {
                  setUpdateSessionFor(null)
                  removeSearchParamIfPresent(searchParams, setSearchParams, 'update')
                },
                onUninstall: setUninstallFor,
              })}
        </Paper>
      </Stack>

      {uninstallFor && (
        <PluginUninstallDialog
          open
          pluginTypeId={uninstallFor}
          displayName={detail.displayName}
          canViewRuns={canViewRuns}
          onClose={() => {
            setUninstallFor(null)
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
          }}
        />
      )}

      <PluginVersionsSection
        repositoryId={detail.repositoryId}
        currentVersion={
          switchFrom?.installedVersion ?? detail.installedVersion ?? detail.installedInstances[0]?.currentVersion ?? null
        }
        installedVersion={detail.installedVersion ?? null}
        target={installTargetOf(detail)}
        sourceSwitchFrom={switchFrom?.slug ?? null}
        latestVersion={detail.latestVersion}
        canManage={canChange}
        blockedTitle={operationTitle}
        onInstalled={() => {
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositoryReleases(repositoryId) })
        }}
      />

      <PluginInstallDialog
        open={installOpen}
        seedKey={detail.repositoryId}
        repositoryId={detail.repositoryId}
        version={detail.latestVersion}
        manifestJson={detail.manifestJson}
        title={switchFrom ? 'Switch plugin source' : 'Install plugin'}
        target={installTargetOf(detail)}
        currentVersion={switchFrom?.installedVersion ?? null}
        installedVersion={detail.installedVersion ?? null}
        sourceSwitchFrom={switchFrom?.slug ?? null}
        onClose={() => {
          setManualInstallFor(null)
          setInstallSessionFor(null)
          setDismissedFor(repositoryId)
          removeSearchParamIfPresent(searchParams, setSearchParams, 'install')
        }}
        onInstalled={() => {
          void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
        }}
      />
    </Box>
  )
}

function OverviewTab({ description, readmeUrl }: { description: string; readmeUrl: string | null }) {
  return (
    <Box>
      {description ? (
        <Typography variant="body2" sx={{ whiteSpace: 'pre-wrap' }}>
          {description}
        </Typography>
      ) : (
        <Typography variant="body2" color="textSecondary">No description.</Typography>
      )}
      {readmeUrl && (
        <Typography variant="body2" sx={{ mt: 2 }}>
          <Link href={readmeUrl} target="_blank" rel="noopener noreferrer">View full README</Link>
        </Typography>
      )}
    </Box>
  )
}

function VersionsTab({ releases }: { releases: import('../../contracts/generated/plugins').PluginMarketplaceRelease[] }) {
  if (releases.length === 0) {
    return <Typography variant="body2" color="textSecondary">No releases.</Typography>
  }
  return (
    <TableContainer component={Paper} variant="outlined">
      <Table size="small">
        <TableHead>
          <TableRow>
            <TableCell>Version</TableCell>
            <TableCell>Released</TableCell>
            <TableCell>Installs</TableCell>
            <TableCell>Changelog</TableCell>
          </TableRow>
        </TableHead>
        <TableBody>
          {releases.map((r) => (
            <TableRow key={r.version}>
              <TableCell>{r.version}</TableCell>
              <TableCell><Timestamp value={r.releasedAtUtc} /></TableCell>
              <TableCell>{r.installCount}</TableCell>
              <TableCell sx={{ maxWidth: 320, whiteSpace: 'pre-wrap' }}>{r.changelog ?? '—'}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </TableContainer>
  )
}

function ScreenshotsTab({ urls }: { urls: string[] }) {
  if (urls.length === 0) {
    return <Typography variant="body2" color="textSecondary">No screenshots.</Typography>
  }
  return (
    <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(220px, 1fr))', gap: 2 }}>
      {urls.map((url) => (
        <Box key={url} component="img" src={url} alt="screenshot" loading="lazy" sx={{ width: '100%', borderRadius: 1 }} />
      ))}
    </Box>
  )
}

function ManifestTab({ json }: { json: string }) {
  return (
    <Box component="pre" sx={{
      p: 2,
      bgcolor: 'background.default',
      fontSize: 12,
      fontFamily: 'monospace',
      overflow: 'auto',
      maxHeight: 480,
      borderRadius: 1,
    }}>
      {tryPrettyPrintJson(json)}
    </Box>
  )
}

function tryPrettyPrintJson(raw: string): string {
  try { return JSON.stringify(JSON.parse(raw), null, 2) } catch { return raw }
}

function pluginTypeIdOf(manifestJson: string): string | null {
  try {
    const parsed = JSON.parse(manifestJson) as Partial<PluginManifest>
    return typeof parsed.pluginTypeId === 'string' && parsed.pluginTypeId.length > 0
      ? parsed.pluginTypeId
      : null
  } catch {
    return null
  }
}

function manifestIsDeploymentBearing(manifest: PluginManifest | null): boolean {
  const deployment = manifest?.deployment as { workloads?: unknown } | undefined
  return Array.isArray(deployment?.workloads) && deployment.workloads.length > 0
}

interface InstalledInstanceRowProps {
  repositoryId: string
  instance: PluginMarketplaceInstance | null
  pluginTypeId: string
  autoUpdateMode: string
  installedVersion: string | null
  canManage: boolean
  updateBlockedTitle?: string
  operationRunning?: boolean
  latestVersion: string
  latestManifest: PluginManifest | null
  latestManifestJson: string | null
  deploymentBearing?: boolean
  autoOpenUpdate?: boolean
  onUpdateDialogClosed?: () => void
}

function renderInstanceHeading(instance: PluginMarketplaceInstance | null, installedVersion: string | null) {
  if (instance) {
    return (
      <>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{instance.displayName}</Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
          {instance.currentVersion ? `Currently v${instance.currentVersion}` : 'Version unknown'}
          {' · '}
          {instance.isEnabled ? 'Enabled' : 'Disabled'}
        </Typography>
      </>
    )
  }
  return (
    <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
      {installedVersion ? `Installed v${installedVersion}` : 'Installed'} · no instances yet
    </Typography>
  )
}

interface UpdateOutcomeAlertsProps {
  updateDoneVersion: string | null
  hostUpgradeReason: string | null
  artifactRejectedReason: string | null
  latestVersion: string
  onDismissHostUpgrade: () => void
  onDismissArtifactRejected: () => void
}

function renderUpdateOutcomeAlerts(props: UpdateOutcomeAlertsProps) {
  const { updateDoneVersion, hostUpgradeReason, artifactRejectedReason, latestVersion } = props
  const { onDismissHostUpgrade, onDismissArtifactRejected } = props
  return (
    <>
    {updateDoneVersion && (
      <Alert severity="success" sx={{ mt: 1 }} data-testid="plugin-update-done">
        Updated to v{updateDoneVersion}.
      </Alert>
    )}
    {hostUpgradeReason && (
      <Alert
        severity="error"
        sx={{ mt: 1 }}
        data-testid="plugin-update-host-upgrade"
        onClose={onDismissHostUpgrade}
      >
        Installed v{latestVersion}, but this backend is too old to run it — {hostUpgradeReason} Upgrade the
        backend.
      </Alert>
    )}
    {artifactRejectedReason && (
      <Alert
        severity="error"
        sx={{ mt: 1 }}
        data-testid="plugin-update-artifact-rejected"
        onClose={onDismissArtifactRejected}
      >
        Installed, but this backend refused the artifact — {artifactRejectedReason}. Install a different
        version, or remove the conflict it names.
      </Alert>
    )}
    </>
  )
}

interface PendingApprovalProps {
  pendingVersion: string
  pendingAnomalies: PluginUpdateAnomaly[]
  holdCuredByUpgrade: boolean
  hostHold: boolean
  deviceTypeHold: string | null
  pythonHold: string | null
  configFields: ReturnType<typeof usePluginConfigFields>
  approvalNotice: string | null
  canManage: boolean
  approvalBusy: boolean
  operationRunning: boolean
  operationTitle: string | undefined
  approving: boolean
  rejecting: boolean
  approveError: Error | null
  rejectError: Error | null
  onApprove: () => void
  onReject: () => void
}

function renderPendingApproval(props: PendingApprovalProps) {
  const { pendingVersion, pendingAnomalies, holdCuredByUpgrade, hostHold, deviceTypeHold, pythonHold, configFields } = props
  const { approvalNotice, canManage, approvalBusy, operationRunning, operationTitle } = props
  const { approving, rejecting, approveError, rejectError, onApprove, onReject } = props
  return (
    <>
      <Divider sx={{ my: 1.5 }} />
      <Alert severity="warning" variant="outlined" sx={{ mb: 1 }} data-testid="pending-approval-alert">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          Update to v{pendingVersion} is on hold
        </Typography>
        <Typography variant="caption" color="textSecondary">
          {hostHold
            ? hostHoldText(holdCuredByUpgrade)
            : deviceTypeHold ?? pythonHold ?? 'Anomalies were detected that require operator approval.'}
        </Typography>
        {pendingAnomalies.length > 0 && (
          <List dense disablePadding sx={{ mt: 0.5 }}>
            {pendingAnomalies.map((a) => {
              const label = ANOMALY_CODE_LABELS[a.code] ?? a.code
              return (
                <ListItem key={a.code} disableGutters sx={{ flexDirection: 'column', alignItems: 'flex-start', gap: 0.25 }}>
                  <Chip
                    label={label}
                    size="small"
                    color={a.severity === 'critical' ? 'error' : 'warning'}
                    variant="outlined"
                  />
                  <PluginAnomalyValueChange anomaly={a} configFields={configFields} />
                </ListItem>
              )
            })}
          </List>
        )}
        {pythonHold && <Link component={RouterLink} to="/app/admin/plugin-pools">Open the Pools tab</Link>}
      </Alert>
      {approvalNotice && (
        <Typography variant="caption" color="successText" sx={{ display: 'block', mb: 0.5 }}>{approvalNotice}</Typography>
      )}
      <Stack direction="row" spacing={1}>
        <Button
          size="small"
          variant="contained"
          color="success"
          disabled={!canManage || approvalBusy || operationRunning || hostHold || deviceTypeHold !== null || pythonHold !== null}
          onClick={onApprove}
          title={operationTitle}
          data-testid="pending-approval-approve-btn"
        >
          {approving ? 'Approving...' : 'Approve'}
        </Button>
        <Button
          size="small"
          variant="outlined"
          color="error"
          disabled={!canManage || approvalBusy}
          onClick={onReject}
          data-testid="pending-approval-reject-btn"
        >
          {rejecting ? 'Rejecting...' : 'Reject'}
        </Button>
      </Stack>
      {approveError && (
        <Alert severity="error" sx={{ mt: 1 }}>{approveError.message}</Alert>
      )}
      {rejectError && (
        <Alert severity="error" sx={{ mt: 1 }}>{rejectError.message}</Alert>
      )}
    </>
  )
}

function grantStateOf(data: PluginPermissionsResponse | undefined) {
  return {
    currentGrant: {
      grantedCodes: (data?.permissions ?? []).filter((p) => p.granted).map((p) => p.code),
      grantedDeviceTypes: data?.deviceTypesGranted ?? [],
      grantedHosts: data?.allHostsGranted ? ['*'] : (data?.hostsGranted ?? []),
    },
    allDeviceTypesGranted: data?.allDeviceTypesGranted === true,
    installed: {
      codes: (data?.permissions ?? []).filter((p) => p.requested).map((p) => p.code),
      deviceTypes: data?.deviceTypesRequested ?? [],
      hosts: data?.hostsRequested ?? [],
    },
  }
}

export function InstalledInstanceRow({ repositoryId, instance, pluginTypeId, autoUpdateMode, installedVersion, canManage, updateBlockedTitle, operationRunning = false, latestVersion, latestManifest, latestManifestJson, deploymentBearing = false, autoOpenUpdate = false, onUpdateDialogClosed }: InstalledInstanceRowProps) {
  const initialMode = (autoUpdateMode ?? 'None') as PluginAutoUpdateMode
  const [mode, setMode] = useState<PluginAutoUpdateMode>(initialMode)
  const [savedNotice, setSavedNotice] = useState<string | null>(null)
  const [approvalNotice, setApprovalNotice] = useState<string | null>(null)
  const [reviewContext, setReviewContext] = useState<
    { pluginInstanceId: string; toVersion: string; observeOnly: boolean; intentId?: string } | null
  >(null)

  const subscriptionQuery = useQuery<AutoUpdateSubscription | null>({
    queryKey: queryKeys.pluginAutoUpdate(pluginTypeId),
    queryFn: ({ signal }) => apiClient.pluginMarketplace.getAutoUpdate(pluginTypeId, signal),
  })

  const saveMutation = useMutation({
    mutationFn: (next: PluginAutoUpdateMode) =>
      apiClient.pluginMarketplace.setAutoUpdate(pluginTypeId, { mode: next }),
    onSuccess: () => {
      setSavedNotice('Saved.')
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginAutoUpdate(pluginTypeId) })
      window.setTimeout(() => setSavedNotice(null), 2000)
    },
  })

  const approveMutation = useMutation({
    mutationFn: (version: string) => apiClient.pluginMarketplace.approveAutoUpdate(pluginTypeId, version),
    onSuccess: () => {
      setApprovalNotice('Approved.')
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginOperations })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginAutoUpdate(pluginTypeId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
      window.setTimeout(() => setApprovalNotice(null), 2000)
    },
  })

  const rejectMutation = useMutation({
    mutationFn: (version: string) => apiClient.pluginMarketplace.rejectAutoUpdate(pluginTypeId, version),
    onSuccess: () => {
      setApprovalNotice('Rejected.')
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginAutoUpdate(pluginTypeId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
      window.setTimeout(() => setApprovalNotice(null), 2000)
    },
  })

  const [asksOpen, setAsksOpen] = useState(false)
  const [updateConsentOpen, setUpdateConsentOpen] = useState(false)
  const [deepLinkHandled, setDeepLinkHandled] = useState(false)
  const [deepLinkFocusPending, setDeepLinkFocusPending] = useState(false)
  const [deepLinkHighlight, setDeepLinkHighlight] = useState(false)
  if (autoOpenUpdate && !deepLinkHandled) {
    setDeepLinkHandled(true)
    if (deploymentBearing) {
      setUpdateConsentOpen(true)
    } else {
      setDeepLinkFocusPending(true)
      setDeepLinkHighlight(true)
    }
  }
  const operationTitle = operationRunning ? PLUGIN_OPERATION_RUNNING_TITLE : undefined
  const updateAvailable = isPluginUpdateAvailable(installedVersion, latestVersion)
  const placement = usePoolPlacement(latestManifest, canManage && updateAvailable, true, { repositoryId, version: latestVersion })
  const pythonRefusal = placement.pythonRefusal
  const updateViaDialog = deploymentBearing || placement.unplaced
  const updateButtonRef = useRef<HTMLButtonElement | null>(null)
  useEffect(() => {
    if (!deepLinkFocusPending || placement.pending) return
    updateButtonRef.current?.focus()
    // eslint-disable-next-line react-hooks/set-state-in-effect -- one-shot request consumed; see above
    setDeepLinkFocusPending(false)
    onUpdateDialogClosed?.()
  }, [deepLinkFocusPending, placement.pending, onUpdateDialogClosed])
  const [updateAnomalies, setUpdateAnomalies] = useState<PluginUpdateAnomaly[] | null>(null)
  const [updateDoneVersion, setUpdateDoneVersion] = useState<string | null>(null)
  const [updateDoneToast, setUpdateDoneToast] = useState(false)
  const [hostUpgradeReason, setHostUpgradeReason] = useState<string | null>(null)
  const [artifactRejectedReason, setArtifactRejectedReason] = useState<string | null>(null)
  const lastGrantRef = useRef<{ grantedCodes: string[]; grantedDeviceTypes: string[]; grantedHosts: string[] } | null>(null)
  const updateMutation = useMutation({
    mutationFn: (vars: {
      granted: { grantedCodes: string[]; grantedDeviceTypes: string[]; grantedHosts: string[] }
      acknowledgedAnomalies?: string[]
    }) =>
      apiClient.pluginRepositories.install(repositoryId, {
        version: latestVersion,
        ...(instance ? { instanceId: instance.pluginInstanceId } : {}),
        displayName: instance?.displayName ?? pluginTypeId,
        isEnabled: instance?.isEnabled ?? false,
        grantedPermissions: vars.granted.grantedCodes,
        grantedDeviceTypes: vars.granted.grantedDeviceTypes,
        grantedHosts: vars.granted.grantedHosts,
        ...(vars.acknowledgedAnomalies !== undefined ? { acknowledgedAnomalies: vars.acknowledgedAnomalies } : {}),
      }),
    onSuccess: (data) => {
      setAsksOpen(false)
      setUpdateAnomalies(null)
      setHostUpgradeReason(null)
      setArtifactRejectedReason(null)
      reportInstallOutcome(data, {
        setHostUpgradeReason,
        setArtifactRejectedReason,
      })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
      if (!data.hostUpgradeReason && !data.artifactRejectedReason) {
        setUpdateDoneVersion(latestVersion)
        setUpdateDoneToast(true)
        window.setTimeout(() => setUpdateDoneVersion(null), 8000)
      }
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginInstances })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTypes })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositoryReleases(repositoryId) })
    },
    onError: (error: unknown) => {
      setUpdateAnomalies(confirmationAnomaliesOf(error))
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginOperations })
    },
  })

  const permissionsQuery = useQuery({
    queryKey: queryKeys.pluginPermissions(pluginTypeId),
    queryFn: ({ signal }) => apiClient.pluginPermissions.get(pluginTypeId, signal),
    enabled: canManage && updateAvailable,
    retry: false,
  })
  const { currentGrant, allDeviceTypesGranted, installed } = grantStateOf(permissionsQuery.data)
  const grantUnreadable = permissionsQuery.isError
  const additionalAsks = additionalUpdateAsks(
    {
      permissions: manifestRequestedPermissions(latestManifest),
      deviceTypes: manifestRequestedDeviceTypes(latestManifest),
      hosts: manifestRequestedHosts(latestManifest),
    },
    currentGrant,
    installed,
    allDeviceTypesGranted,
  )
  const latestReqCodes = manifestRequestedPermissions(latestManifest).map((p) => p.code)
  const latestReqTypes = manifestRequestedDeviceTypes(latestManifest)
  const latestReqHosts = manifestRequestedHosts(latestManifest)
  const applyUpdate = (chosen: { grantedCodes: string[]; grantedDeviceTypes: string[]; grantedHosts: string[] }) => {
    const merged = mergeUpdateGrant(
      currentGrant,
      chosen,
      { codes: latestReqCodes, deviceTypes: latestReqTypes, hosts: latestReqHosts },
      allDeviceTypesGranted,
    )
    lastGrantRef.current = merged
    updateMutation.mutate({ granted: merged })
  }

  const subscription = subscriptionQuery.data ?? null
  const hasPending = Boolean(subscription?.pendingApprovalVersion)
  const pendingVersion = subscription?.pendingApprovalVersion ?? ''
  const pendingAnomalies = subscription?.pendingApprovalAnomalies ?? []
  const hostHold = subscription?.pendingApprovalIsRefusalHold === true
  const deviceTypeHold = deviceTypeChoiceText(pendingAnomalies)
  const pythonHold = pythonHoldText(pendingAnomalies)
  const configFields = usePluginConfigFields(pluginTypeId, latestManifest, [
    ...latestReqHosts,
    ...pendingAnomalies
      .filter((a) => a.code === 'hosts_changed')
      .flatMap((a) => [a.previous ?? '', a.candidate ?? ''].join(',').split(',')),
  ])
  const approvalBusy = approveMutation.isPending || rejectMutation.isPending

  return (
    <Box>
      {renderInstanceHeading(instance, installedVersion)}

      {instance && (
        <PluginUpdateProgressAffordance
          pluginInstanceId={instance.pluginInstanceId}
          onView={(ctx) =>
            setReviewContext({
              pluginInstanceId: ctx.pluginInstanceId,
              toVersion: ctx.toVersion,
              observeOnly: true,
              intentId: ctx.intentId,
            })
          }
          onTerminalSuccess={() => {
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
          }}
        />
      )}

      <FormControl fullWidth size="small">
        <InputLabel id={`mode-${pluginTypeId}`}>Mode</InputLabel>
        <Select
          labelId={`mode-${pluginTypeId}`}
          value={mode}
          label="Mode"
          disabled={!canManage}
          onChange={(e) => setMode(e.target.value as PluginAutoUpdateMode)}
        >
          {AUTO_UPDATE_OPTIONS.map((opt) => (
            <MenuItem key={opt.value} value={opt.value}>
              <Box>
                <Typography variant="body2">{opt.label}</Typography>
                <Typography variant="caption" color="textSecondary">{opt.description}</Typography>
              </Box>
            </MenuItem>
          ))}
        </Select>
      </FormControl>
      <Stack direction="row" sx={{ mt: 1, alignItems: 'center', justifyContent: 'space-between' }}>
        {savedNotice && <Typography variant="caption" color="successText">{savedNotice}</Typography>}
        <Button
          size="small"
          variant="contained"
          disabled={!canManage || mode === initialMode || saveMutation.isPending}
          onClick={() => saveMutation.mutate(mode)}
        >
          {saveMutation.isPending ? 'Saving...' : 'Save'}
        </Button>
      </Stack>
      {saveMutation.error && (
        <Alert severity="error" sx={{ mt: 1 }}>{(saveMutation.error as Error).message}</Alert>
      )}

      {updateAvailable && (
        <>
          <Divider sx={{ my: 1.5 }} />
          {updateMutation.isPending && (
            <Box sx={{ mb: 1 }} data-testid="plugin-update-running">
              <Typography variant="caption" color="textSecondary">
                Updating to v{latestVersion}…
              </Typography>
              <LinearProgress sx={{ mt: 0.5 }} />
            </Box>
          )}
          <Button
            ref={updateButtonRef}
            size="small"
            variant={deepLinkHighlight ? 'contained' : 'outlined'}
            disabled={!canManage || updateMutation.isPending || updateBlockedTitle !== undefined || operationRunning || placement.pending || pythonRefusal !== null || permissionsQuery.isPending || grantUnreadable}
            title={updateBlockedTitle ?? operationTitle ?? pythonRefusal ?? undefined}
            data-testid="user-update-btn"
            onBlur={() => setDeepLinkHighlight(false)}
            onClick={() => {
              setDeepLinkHighlight(false)
              if (updateViaDialog) {
                setUpdateConsentOpen(true)
                return
              }
              if (additionalAsks.permissions.length === 0 && additionalAsks.deviceTypes.length === 0 && additionalAsks.hosts.length === 0) {
                applyUpdate({ grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] })
              } else {
                setAsksOpen(true)
              }
            }}
          >
            {updateMutation.isPending ? 'Updating...' : `Update to v${latestVersion}`}
          </Button>
          {pythonRefusal && !(pythonHold && pendingVersion === latestVersion) && (
            <PythonRefusalNotice refusal={pythonRefusal} sx={{ mt: 1 }} />
          )}
          {grantUnreadable && (
            <Alert
              severity="error"
              sx={{ mt: 1 }}
              data-testid="update-grant-unreadable"
              action={<Button color="inherit" size="small" onClick={() => void permissionsQuery.refetch()}>Retry</Button>}
            >
              The plugin's current permissions could not be read, so this update cannot be confirmed without losing them. Retry.
            </Alert>
          )}
          {updateMutation.error && updateAnomalies === null && (
            <Alert severity="error" sx={{ mt: 1 }}>{(updateMutation.error as Error).message}</Alert>
          )}
        </>
      )}
      {renderUpdateOutcomeAlerts({
        updateDoneVersion,
        hostUpgradeReason,
        artifactRejectedReason,
        latestVersion,
        onDismissHostUpgrade: () => setHostUpgradeReason(null),
        onDismissArtifactRejected: () => setArtifactRejectedReason(null),
      })}
      <Snackbar
        open={updateDoneToast}
        autoHideDuration={6000}
        onClose={() => setUpdateDoneToast(false)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="success" onClose={() => setUpdateDoneToast(false)}>
          Updated to v{updateDoneVersion}.
        </Alert>
      </Snackbar>
      <PluginAdditionalAsksDialog
        open={asksOpen}
        newPermissions={additionalAsks.permissions}
        newDeviceTypes={additionalAsks.deviceTypes}
        newHosts={additionalAsks.hosts}
        onConfirm={(granted) => applyUpdate(granted)}
        onClose={() => setAsksOpen(false)}
        busy={updateMutation.isPending}
        configFields={configFields}
      />

      {updateViaDialog && (
        <PluginInstallDialog
          open={updateConsentOpen}
          seedKey={`update-${instance?.pluginInstanceId ?? pluginTypeId}-${latestVersion}`}
          repositoryId={repositoryId}
          version={latestVersion}
          manifestJson={latestManifestJson}
          title={`Update to v${latestVersion}`}
          target={{ kind: 'changeVersion', instance }}
          currentVersion={instance?.currentVersion ?? installedVersion}
          onClose={() => { setUpdateConsentOpen(false); onUpdateDialogClosed?.() }}
          onInstalled={(response) => {
            setHostUpgradeReason(null)
            setArtifactRejectedReason(null)
            reportInstallOutcome(response, {
              setHostUpgradeReason,
              setArtifactRejectedReason,
            })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
          }}
        />
      )}

      <PluginInstallAnomalyModal
        open={updateAnomalies !== null}
        anomalies={updateAnomalies ?? []}
        busy={updateMutation.isPending}
        configFields={configFields}
        onConfirm={(acknowledgedCodes) =>
          updateMutation.mutate({
            granted: lastGrantRef.current ?? { grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [] },
            acknowledgedAnomalies: acknowledgedCodes,
          })
        }
        onClose={() => {
          setUpdateAnomalies(null)
          updateMutation.reset()
        }}
      />

      {hasPending &&
        renderPendingApproval({
          pendingVersion,
          pendingAnomalies,
          holdCuredByUpgrade: subscription?.pendingApprovalHoldCuredByUpgrade === true,
          hostHold,
          deviceTypeHold,
          pythonHold,
          configFields,
          approvalNotice,
          canManage,
          approvalBusy,
          operationRunning,
          operationTitle,
          approving: approveMutation.isPending,
          rejecting: rejectMutation.isPending,
          approveError: approveMutation.error,
          rejectError: rejectMutation.error,
          onApprove: () => {
            if (deploymentBearing && instance) {
              setReviewContext({ pluginInstanceId: instance.pluginInstanceId, toVersion: pendingVersion, observeOnly: false })
            } else {
              approveMutation.mutate(pendingVersion)
            }
          },
          onReject: () => rejectMutation.mutate(pendingVersion),
        })}

      {deploymentBearing && instance && reviewContext !== null && (
        <WorkloadUpdateFlowDialog
          moduleInstanceId={instance.pluginInstanceId}
          pluginTypeId={pluginTypeId}
          toVersion={reviewContext?.toVersion ?? ''}
          open={reviewContext !== null}
          observeOnly={reviewContext?.observeOnly}
          observeIntentId={reviewContext?.intentId}
          onClose={() => {
            setReviewContext(null)
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginMarketplaceDetail(repositoryId) })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
            void queryClient.invalidateQueries({ queryKey: queryKeys.pluginAutoUpdate(pluginTypeId) })
          }}
        />
      )}
    </Box>
  )
}
