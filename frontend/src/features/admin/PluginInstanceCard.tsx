import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import IconButton from '@mui/material/IconButton'
import Menu from '@mui/material/Menu'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import MoreVertIcon from '@mui/icons-material/MoreVert'
import { apiClient } from '../../lib/api'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { queryKeys } from '../../lib/queryKeys'
import { getHealthTone, toneToChipColor } from '../ui/statusTone'
import {
  type PluginInstanceResponse,
  PluginSignatureStatus,
  type PluginTypeResponse,
} from '../../contracts/generated/plugins'
import { PluginAccessPanel } from './PluginAccessPanel'
import { PluginInstanceReachableHosts } from './PluginInstanceReachableHosts'
import { isConfigHostToken } from './pluginConfigHosts'
import { InstanceActionButtons } from './InstanceActionButtons'
import { SignatureBadge } from './SignatureBadge'
import { PluginVerifiedBadge } from './PluginVerifiedBadge'
import { PendingApprovalBadge } from './PendingApprovalBadge'
import { Timestamp } from '../../lib/Timestamp'
import { stateTone } from '../workloads/deployment/workloadState'
import type { PluginWorkloadHealth } from './pluginWorkloadHealth'

function InstancePendingApprovalBadge({ pluginTypeId }: { pluginTypeId: string }) {
  const { data } = useQuery({
    queryKey: queryKeys.pluginAutoUpdate(pluginTypeId),
    queryFn: ({ signal }) => apiClient.pluginMarketplace.getAutoUpdate(pluginTypeId, signal),
    throwOnError: false,
  })

  if (!data?.pendingApprovalVersion) return null
  return <PendingApprovalBadge version={data.pendingApprovalVersion} />
}

function deleteFailureText(cause: string, canManage: boolean): string {
  return canManage
    ? `The last delete attempt failed: ${cause} Finish the delete before using it again.`
    : 'The last delete attempt failed.'
}

function renderDeletingCard(
  instance: PluginInstanceResponse,
  pluginInstallOn: boolean,
  onDelete: (() => void) | null,
  children: React.ReactNode,
  canManage: boolean,
) {
  return (
    <Paper variant="outlined" role="group" aria-label={`Plugin instance ${instance.displayName}`} sx={{ p: 2, borderRadius: 1.5 }}>
      <Stack spacing={1.5}>
        <Box sx={{ display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: 1 }}>
          <Box sx={{ minWidth: 0 }}>
            <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>{instance.displayName}</Typography>
            <Typography variant="caption" color="textSecondary">{instance.pluginDisplayName}</Typography>
          </Box>
          <Chip label="Deleting" color="warning" size="small" data-testid="deleting-badge" />
        </Box>
        <Alert severity={instance.deletionCause ? 'warning' : 'info'}>
          {instance.deletionCause
            ? deleteFailureText(instance.deletionCause, canManage)
            : instance.isEnabled
              ? 'Deleting… The plugin is undoing what it set up outside Reeve. If this does not finish within a minute, retry the delete.'
              : 'Deleting… The instance is disabled. If this does not finish, retry the delete.'}
        </Alert>
        {onDelete ? (
          <Box>
            <Button
              variant="outlined"
              color="error"
              size="small"
              onClick={onDelete}
              disabled={!pluginInstallOn}
              title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            >
              Delete (retry)
            </Button>
          </Box>
        ) : null}
        {children}
      </Stack>
    </Paper>
  )
}

function renderHealthBadges(instance: PluginInstanceResponse, workloadHealth: PluginWorkloadHealth | null | undefined) {
  return (
    <>
    {workloadHealth ? (
      <Tooltip
        title={`${workloadHealth.message ? workloadHealth.message + ' ' : ''}Health: ${instance.healthStatus}; open Deployment for its workloads.`}
        placement="top"
      >
        <Chip
          label={`Workload ${workloadHealth.state}`}
          color={toneToChipColor(stateTone(workloadHealth.state))}
          size="small"
          data-testid="workload-health-chip"
        />
      </Tooltip>
    ) : null}
    {workloadHealth && instance.healthStatus === 'Healthy' ? null : (
      <Tooltip
        title={
          instance.healthReplicaId
            ? `Health across the replicas; the plugin's own report from replica ${instance.healthReplicaId} decided it.`
            : 'Health across the replicas, decided by a workload or the adapter session.'
        }
        placement="top"
      >
        <Chip
          label={
            instance.healthReplicaId
              ? `${instance.healthStatus} · ${instance.healthReplicaId}`
              : instance.healthStatus
          }
          color={toneToChipColor(getHealthTone(instance.healthStatus))}
          size="small"
          data-testid="health-status-chip"
        />
      </Tooltip>
    )}
    </>
  )
}

function renderStatusBadges(instance: PluginInstanceResponse, canManage: boolean) {
  return (
    <>
    <Chip
      label={instance.isEnabled ? 'Enabled' : 'Disabled'}
      color={toneToChipColor(instance.isEnabled ? 'success' : 'neutral')}
      size="small"
      variant="outlined"
    />
    {instance.signatureStatus === PluginSignatureStatus.Verified ||
    instance.signatureStatus === PluginSignatureStatus.Unsigned ||
    instance.signatureStatus === PluginSignatureStatus.VerificationFailed ? (
      <SignatureBadge status={instance.signatureStatus} />
    ) : null}
    {instance.isEnabled ? <InstancePendingApprovalBadge pluginTypeId={instance.pluginTypeId} /> : null}
    {instance.hostUpgradeReason ? (
      <Tooltip
        title={canManage ? `${instance.hostUpgradeReason} Upgrade the backend.` : 'This backend is too old to run the package.'}
        placement="top"
      >
        <Chip
          label="Backend too old"
          color="error"
          size="small"
          data-testid="host-upgrade-badge"
        />
      </Tooltip>
    ) : null}
    {!instance.hostUpgradeReason && instance.artifactRejectedReason ? (
      <Tooltip
        title={canManage
          ? `${instance.artifactRejectedReason}. Install a different version, or remove the conflict it names.`
          : 'This backend refused the package.'}
        placement="top"
      >
        <Chip
          label="Rejected"
          color="error"
          size="small"
          data-testid="artifact-rejected-badge"
        />
      </Tooltip>
    ) : null}
    </>
  )
}

function ActionRow({ children }: { children: React.ReactNode }) {
  return (
    <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
      {children}
    </Stack>
  )
}

function DeploymentButton({ onClick }: { onClick: () => void }) {
  return <Button variant="outlined" size="small" onClick={onClick}>Deployment</Button>
}

type ManagerHandlers = Pick<
  PluginInstanceCardProps,
  | 'onToggleEnabled'
  | 'onEdit'
  | 'onEditConfiguration'
  | 'onResync'
  | 'onReload'
  | 'onDiagnostics'
  | 'onDownloadDiagnostics'
  | 'onDeployment'
  | 'onView'
  | 'onDelete'
>

function ManagerActions({
  instance,
  pluginType,
  handlers,
}: {
  instance: PluginInstanceResponse
  pluginType: PluginTypeResponse | undefined
  handlers: ManagerHandlers
}) {
  const [menuAnchor, setMenuAnchor] = useState<HTMLElement | null>(null)
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const closeMenu = () => setMenuAnchor(null)
  const runAndClose = (fn: () => void) => () => { closeMenu(); fn() }

  return (
    <>
      <ActionRow>
        <Tooltip title={pluginInstallOn ? '' : CAPABILITY_SWITCHED_OFF_TITLE}>
          <FormControlLabel
            control={<Switch size="small" checked={instance.isEnabled} disabled={!pluginInstallOn} onChange={(e) => handlers.onToggleEnabled(e.target.checked)} />}
            label={<Typography variant="body2">{instance.isEnabled ? 'Enabled' : 'Disabled'}</Typography>}
          />
        </Tooltip>
        <Button variant="outlined" size="small" onClick={handlers.onEdit} disabled={!pluginType}>Edit</Button>
        {pluginType?.supportsConfigFlow ? (
          <Button variant="outlined" size="small" onClick={handlers.onEditConfiguration}>Edit configuration</Button>
        ) : null}
        <DeploymentButton onClick={handlers.onDeployment} />
        <InstanceActionButtons instance={instance} />
        {(instance.views ?? []).map((view) => (
          <Button key={view.viewId} variant="outlined" size="small" onClick={() => handlers.onView?.(view.viewId)}>
            {view.label}
          </Button>
        ))}
        <IconButton
          size="small"
          aria-label={`More actions for ${instance.displayName}`}
          aria-haspopup="menu"
          aria-expanded={menuAnchor !== null}
          onClick={(e) => setMenuAnchor(e.currentTarget)}
        >
          <MoreVertIcon fontSize="small" />
        </IconButton>
      </ActionRow>

      <Menu anchorEl={menuAnchor} open={menuAnchor !== null} onClose={closeMenu}>
        <MenuItem onClick={runAndClose(handlers.onResync)}>Resync</MenuItem>
        <MenuItem onClick={runAndClose(handlers.onReload)}>Reload</MenuItem>
        <MenuItem onClick={runAndClose(handlers.onDiagnostics)}>Diagnostics</MenuItem>
        <MenuItem onClick={runAndClose(handlers.onDownloadDiagnostics)}>Download diagnostics</MenuItem>
        <Divider />
        <MenuItem
          onClick={runAndClose(handlers.onDelete)}
          disabled={!pluginInstallOn}
          title={pluginInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          sx={{ color: 'errorText.main' }}
        >
          Delete
        </MenuItem>
      </Menu>

      <Accordion disableGutters elevation={0} sx={{ '&:before': { display: 'none' } }} slotProps={{ transition: { unmountOnExit: true } }}>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="body2">What this plugin can access</Typography>
        </AccordionSummary>
        <AccordionDetails>
          <PluginAccessPanel
            pluginTypeId={instance.pluginTypeId}
            canManage
            configFields={pluginType?.configurationSchema}
          />
          {(pluginType?.requestedHosts ?? []).some(isConfigHostToken) ? (
            <PluginInstanceReachableHosts instanceId={instance.id} configFields={pluginType?.configurationSchema} />
          ) : null}
        </AccordionDetails>
      </Accordion>
    </>
  )
}

export interface PluginInstanceCardProps {
  instance: PluginInstanceResponse
  pluginType: PluginTypeResponse | undefined
  canManage: boolean
  workloadHealth?: PluginWorkloadHealth | null
  onToggleEnabled: (isEnabled: boolean) => void
  onEdit: () => void
  onEditConfiguration: () => void
  onResync: () => void
  onReload: () => void
  onDiagnostics: () => void
  onDownloadDiagnostics: () => void
  onDeployment: () => void
  onView?: (viewId: string) => void
  onDelete: () => void
  children?: React.ReactNode
}

export function PluginInstanceCard({ instance, pluginType, canManage, workloadHealth, children, ...handlers }: PluginInstanceCardProps) {
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')

  if (instance.deletingSinceUtc) {
    return renderDeletingCard(instance, pluginInstallOn, canManage ? handlers.onDelete : null, children, canManage)
  }

  return (
    <Paper variant="outlined" role="group" aria-label={`Plugin instance ${instance.displayName}`} sx={{ p: 2, borderRadius: 1.5 }}>
      <Stack spacing={1.5}>
        <Box sx={{ display: 'flex', flexDirection: { xs: 'column', sm: 'row' }, alignItems: 'flex-start', justifyContent: 'space-between', gap: 1 }}>
          <Box sx={{ minWidth: 0 }}>
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap' }}>
              <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>{instance.displayName}</Typography>
              {pluginType?.verified ? <PluginVerifiedBadge /> : null}
            </Box>
            <Typography variant="caption" color="textSecondary">{instance.pluginDisplayName}</Typography>
          </Box>
          <Stack direction="row" spacing={0.5} useFlexGap sx={{ flexWrap: 'wrap', maxWidth: '100%' }}>
            {renderHealthBadges(instance, workloadHealth)}
            {renderStatusBadges(instance, canManage)}
          </Stack>
        </Box>

        <Typography variant="caption" color="textSecondary">
          {instance.pluginTypeId}
          {instance.installedVersion ? ` · v${instance.installedVersion}` : ''}
        </Typography>

        {instance.healthMessage ? (
          <Typography variant="caption" color="textSecondary">{instance.healthMessage}</Typography>
        ) : null}

        {instance.lastSuccessfulCheckAtUtc ? (
          <Box>
            <Typography variant="caption" color="textSecondary">Last healthy check (any replica)</Typography>
            <Typography variant="body2"><Timestamp value={instance.lastSuccessfulCheckAtUtc} /></Typography>
          </Box>
        ) : null}

        {children}

        {canManage ? (
          <ManagerActions instance={instance} pluginType={pluginType} handlers={handlers} />
        ) : (
          <ActionRow>
            <DeploymentButton onClick={handlers.onDeployment} />
          </ActionRow>
        )}
      </Stack>
    </Paper>
  )
}
