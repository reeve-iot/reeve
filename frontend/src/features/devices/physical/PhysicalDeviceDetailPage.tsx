import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link as RouterLink, useNavigate, useParams } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import Grid from '@mui/material/Grid'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import MuiLink from '@mui/material/Link'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Skeleton from '@mui/material/Skeleton'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import IconButton from '@mui/material/IconButton'
import EditIcon from '@mui/icons-material/Edit'
import Typography from '@mui/material/Typography'
import HubOutlinedIcon from '@mui/icons-material/HubOutlined'
import { InfoTip } from '../../../components/InfoTip'
import { apiClient } from '../../../lib/api'
import { formatJson, toTitleCase } from '../../../lib/format'
import { Timestamp } from '../../../lib/Timestamp'
import { queryKeys } from '../../../lib/queryKeys'
import { usePermissions } from '../../auth/authStore'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { BASIC_TILE_ANCHOR } from '../basicTileAnchor'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { PluginRemovalNotices } from '../PluginRemovalNotices'
import { usePhysicalRemovalNotices } from '../useRemovalNotices'
import { getCategoryIcon, getCategoryName, resolveCapabilityLabel } from '../deviceCategory'
import { toControlPanelDevice } from './physicalDeviceAdapter'
import { RediscoverMenuItem, RediscoveryResult } from './DeviceModelSection'
import { useRediscovery } from './useRediscovery'
import { PhysicalDeviceRenameDialog } from './PhysicalDeviceRenameDialog'
import { WorkloadObservationBadge } from './WorkloadObservationBadge'
import { BasicDeviceActivityCard } from '../basic/BasicDeviceActivityCard'
import { useHistoryFollowsDeviceState } from '../useHistoryFollowsDeviceState'
import { RecentCommandsList } from '../components/RecentCommandsList'
import { countStateFields } from '../components/diagnosticsBlocks'
import { DiagnosticsBlock, DiagnosticsSection } from '../components/DiagnosticsSection'
import { DiagnosticCapabilitiesBlock } from '../controls/DiagnosticCapabilitiesBlock'
import { DeviceGlanceCard } from '../components/DeviceGlanceCard'
import { DeviceHeader } from '../components/DeviceHeader'
import { DeviceTabs, type DeviceTabSpec } from '../components/DeviceTabs'
import { useDiagnosticsVisible } from '../components/useDiagnosticsVisible'
import { DeviceCommandTargetProvider } from '../DeviceCommandTargetProvider'
import { UnmappedPropertyList } from '../controls/UnmappedPropertiesPanel'
import type { CapabilityAvailability } from '../../../contracts/capabilityAvailability'

const NO_CAPABILITIES: readonly CapabilityAvailability[] = []

function parseCapabilityValue(rawValue: string) {
  const trimmedValue = rawValue.trim()

  if (trimmedValue === 'true') {
    return true
  }

  if (trimmedValue === 'false') {
    return false
  }

  if (trimmedValue !== '' && !Number.isNaN(Number(trimmedValue))) {
    return Number(trimmedValue)
  }

  try {
    return JSON.parse(trimmedValue)
  } catch {
    return trimmedValue
  }
}

function buildRemovalMessage(logicalDeviceDisplayName: string, otherSourceCount: number | null): string {
  if (otherSourceCount === null) {
    return (
      `Removes this source from ${logicalDeviceDisplayName}. If it is the last source of ` +
      `${logicalDeviceDisplayName}, the device itself goes too, with its scenes' actions, helpers and ` +
      'access grants.'
    )
  }

  if (otherSourceCount > 0) {
    return (
      `Removes this copy. ${logicalDeviceDisplayName} keeps its other ${otherSourceCount} ` +
      `source${otherSourceCount === 1 ? '' : 's'}.`
    )
  }

  return (
    `This is the only source of ${logicalDeviceDisplayName}. Removing it removes the device itself, ` +
    "with its scenes' actions, helpers and access grants."
  )
}

function usePhysicalDevicePage() {
  const { sourceId } = useParams<{ sourceId: string }>()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const canManageDevices = permissions.includes('devices.manage')
  const showDiagnostics = useDiagnosticsVisible()

  const detailQuery = useQuery({
    queryKey: queryKeys.physicalDevice(sourceId ?? ''),
    queryFn: ({ signal }) => apiClient.physicalDevices.get(sourceId ?? '', signal),
    enabled: Boolean(sourceId),
  })

  const logicalDeviceQuery = useQuery({
    queryKey: queryKeys.typedDevice(detailQuery.data?.logicalDeviceId ?? ''),
    queryFn: ({ signal }) => apiClient.devices.getTypedDevice(detailQuery.data?.logicalDeviceId ?? '', signal),
    enabled: Boolean(detailQuery.data?.logicalDeviceId),
  })
  useHistoryFollowsDeviceState(logicalDeviceQuery.data?.id, logicalDeviceQuery.data?.canonicalState)

  const physicalDevicesQuery = useQuery({
    queryKey: queryKeys.physicalDevices,
    queryFn: ({ signal }) => apiClient.physicalDevices.list(signal),
    enabled: canManageDevices,
  })

  const rediscovery = useRediscovery({
    deviceSourceId: sourceId ?? '',
    logicalDeviceId: detailQuery.data?.logicalDeviceId ?? '',
  })

  const [selectedCapability, setSelectedCapability] = useState('')
  const [capabilityValue, setCapabilityValue] = useState('')
  const [commandFeedback, setCommandFeedback] = useState<string | null>(null)
  const [renameOpen, setRenameOpen] = useState(false)
  const [removeConfirmOpen, setRemoveConfirmOpen] = useState(false)
  const removalNotices = usePhysicalRemovalNotices(sourceId ?? '', removeConfirmOpen)
  const [removeFeedback, setRemoveFeedback] = useState<string | null>(null)

  const otherSourceCount = useMemo(() => {
    const logicalDeviceId = detailQuery.data?.logicalDeviceId
    if (!physicalDevicesQuery.data || !logicalDeviceId) {
      return null
    }
    return physicalDevicesQuery.data.filter(
      (device) => device.logicalDeviceId === logicalDeviceId && device.deviceSourceId !== sourceId,
    ).length
  }, [detailQuery.data?.logicalDeviceId, physicalDevicesQuery.data, sourceId])

  const controllableCapabilities = useMemo(
    () => detailQuery.data?.capabilities?.filter((capability) => capability.isControllable) ?? [],
    [detailQuery.data?.capabilities],
  )

  const commandMutation = useMutation({
    mutationFn: (properties: Record<string, unknown>) =>
      apiClient.physicalDevices.setRawProperties(sourceId ?? '', { properties }),
    onSuccess: (response) => {
      setCommandFeedback(`Command ${response.commandName} is ${response.status.toLowerCase()}.`)
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevice(sourceId ?? '') })
    },
    onError: (error) => {
      setCommandFeedback(error.message)
    },
  })

  const removeMutation = useMutation<Awaited<ReturnType<typeof apiClient.physicalDevices.remove>>, Error, string | undefined>({
    mutationFn: () => apiClient.physicalDevices.remove(sourceId ?? ''),
    onSuccess: (result, logicalDeviceId) => {
      setRemoveConfirmOpen(false)

      queryClient.removeQueries({ queryKey: queryKeys.physicalDevice(sourceId ?? ''), exact: true })
      void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })

      if (result.removedLogicalDeviceId) {
        void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
        void navigate('/app/devices')
        return
      }

      if (!logicalDeviceId) {
        void navigate('/app/devices')
        return
      }
      void queryClient.invalidateQueries({ queryKey: queryKeys.logicalDevices.detail(logicalDeviceId) })
      void navigate(`/app/logical-devices/${logicalDeviceId}`)
    },
    onError: (error) => {
      setRemoveConfirmOpen(false)
      setRemoveFeedback(error.message)
    },
  })
  return {
    sourceId,
    canManageDevices,
    showDiagnostics,
    detailQuery,
    logicalDeviceQuery,
    rediscovery,
    selectedCapability,
    setSelectedCapability,
    capabilityValue,
    setCapabilityValue,
    commandFeedback,
    setCommandFeedback,
    renameOpen,
    setRenameOpen,
    removeConfirmOpen,
    setRemoveConfirmOpen,
    removalNotices,
    removeFeedback,
    setRemoveFeedback,
    otherSourceCount,
    controllableCapabilities,
    commandMutation,
    removeMutation,
  }
}

type PhysicalPageContext = ReturnType<typeof usePhysicalDevicePage>
type PhysicalDetail = NonNullable<PhysicalPageContext['detailQuery']['data']>

function buildPhysicalPageView(c: PhysicalPageContext, detail: PhysicalDetail) {
  const { selectedCapability, controllableCapabilities, setCommandFeedback, commandMutation, capabilityValue } = c
  const resolvedCapability =
    selectedCapability || controllableCapabilities[0]?.capabilityKey || ''
  const controlPanelDevice = toControlPanelDevice(detail)

  function submitCommand(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!resolvedCapability) {
      setCommandFeedback('Choose a controllable capability before sending a command.')
      return
    }

    setCommandFeedback(null)
    commandMutation.mutate({ [resolvedCapability]: parseCapabilityValue(capabilityValue) })
  }

  return {
    detail,
    isTelemetryStale: detail.freshness.trim().toLowerCase() !== 'fresh',
    canControl: detail.effectiveAccess.canControl,
    isReadOnlyDevice: controllableCapabilities.length === 0,
    resolvedCapability,
    categoryIcon: getCategoryIcon(detail.deviceType, {
      sx: { fontSize: '2rem', color: 'primary.main' },
    }),
    controlPanelDevice,
    identifierRows: [
      { label: 'Plugin', value: detail.pluginDisplayName || detail.pluginTypeId || '—', copyable: false },
      { label: 'Reported name', value: detail.reportedName ?? 'Not reported', copyable: false },
      { label: 'External ID', value: detail.externalId, copyable: true },
      { label: 'Device source ID', value: detail.deviceSourceId, copyable: true },
      { label: 'Logical device ID', value: detail.logicalDeviceId, copyable: true },
      { label: 'Firmware', value: detail.firmwareVersion ?? 'Not reported', copyable: false },
      { label: 'Failover priority', value: String(detail.priority), copyable: false },
      { label: 'Access resolved by', value: toTitleCase(detail.effectiveAccess.resolutionSource), copyable: false },
    ],
    submitCommand,
  }
}

type PhysicalPageFull = PhysicalPageContext & ReturnType<typeof buildPhysicalPageView>

function renderMissingSourceId() {
  return (
    <Box sx={{ p: 3 }}>
      <Alert severity="error">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          Device source id is missing
        </Typography>
        <Typography variant="body2" color="textSecondary">
          Open this page from the physical device inventory to view a specific device source.
        </Typography>
      </Alert>
    </Box>
  )
}

function renderDetailError(error: Error, refetch: () => Promise<unknown>) {
  return (
    <Box sx={{ p: 3 }}>
      <Alert
        severity="error"
        action={
          <Button color="inherit" size="small" onClick={() => void refetch()}>
            Retry
          </Button>
        }
      >
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          Device source detail is unavailable
        </Typography>
        <Typography variant="body2" color="textSecondary">
          {error.message}
        </Typography>
      </Alert>
    </Box>
  )
}

function renderDetailLoading() {
  return (
    <Box sx={{ p: 3 }}>
      <Skeleton variant="rectangular" height={140} sx={{ borderRadius: 2, mb: 3 }} />
      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 6 }}>
          <Skeleton variant="rectangular" height={300} sx={{ borderRadius: 2 }} />
        </Grid>
        <Grid size={{ xs: 12, lg: 6 }}>
          <Skeleton variant="rectangular" height={300} sx={{ borderRadius: 2 }} />
        </Grid>
      </Grid>
    </Box>
  )
}

function renderCapabilityOptions(c: PhysicalPageFull) {
  const { controllableCapabilities, resolvedCapability, canControl, setCapabilityValue } = c
  const selected = controllableCapabilities.find((capability) => capability.capabilityKey === resolvedCapability)
  const options = selected?.allowedValues
  if (!options || options.length === 0) return null
  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5, alignItems: 'center' }}>
      <Typography variant="caption" color="textSecondary">Options:</Typography>
      {options.map((option) => (
        <Chip
          key={option}
          label={option}
          size="small"
          variant="outlined"
          onClick={canControl ? () => setCapabilityValue(option) : undefined}
          sx={{ cursor: canControl ? 'pointer' : 'default', fontSize: '0.7rem' }}
        />
      ))}
    </Box>
  )
}

function renderWorkloadBadge(c: PhysicalPageFull) {
  const { detail } = c
  if (!(detail.workloadObservation && detail.workloadObservation.length > 0)) return null
  return (
    <Box sx={{ mb: 2 }}>
      <WorkloadObservationBadge observation={detail.workloadObservation} />
    </Box>
  )
}

function renderIdentifiers(c: PhysicalPageFull) {
  const { canManageDevices, identifierRows } = c
  if (!canManageDevices) return null
  return (
    <DiagnosticsBlock id="identifiers" title="Source identifiers" count={identifierRows.length}>
      <Stack direction="row" spacing={2} sx={{ alignItems: 'center', flexWrap: 'wrap', gap: 2 }}>
        {identifierRows.map((row) => (
          <Box key={row.label}>
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
              {row.label}
            </Typography>
            <Chip
              label={row.value}
              variant="outlined"
              size="small"
              onClick={row.copyable ? () => void navigator.clipboard.writeText(row.value) : undefined}
              sx={{ mt: 0.5, fontFamily: row.copyable ? 'monospace' : undefined, cursor: row.copyable ? 'pointer' : 'default' }}
            />
          </Box>
        ))}
      </Stack>
    </DiagnosticsBlock>
  )
}

function renderRawCommand(c: PhysicalPageFull) {
  const { canControl, capabilityValue, commandFeedback, commandMutation, controllableCapabilities, detail, resolvedCapability, setCapabilityValue, setSelectedCapability, submitCommand } = c
  if (!(controllableCapabilities.length > 0)) return null
  return (
    <DiagnosticsBlock id="raw-command" title="Raw command" count={controllableCapabilities.length}>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1.5 }}>
        Send a value straight to one capability of this source, bypassing the typed controls.
      </Typography>
      <Stack spacing={2} component="form" onSubmit={submitCommand}>
        <FormControl fullWidth size="small" disabled={!canControl}>
          <InputLabel htmlFor="source-capability-select">Capability</InputLabel>
          <Select
            native
            value={resolvedCapability}
            onChange={(e) => setSelectedCapability(e.target.value as string)}
            slotProps={{ input: { id: 'source-capability-select' } }}
            label="Capability"
            disabled={!canControl}
          >
            {controllableCapabilities.map((capability) => (
              <option key={capability.capabilityKey} value={capability.capabilityKey}>
                {resolveCapabilityLabel(detail.capabilities, capability.capabilityKey)}
              </option>
            ))}
          </Select>
        </FormControl>

        <TextField
          label="Value"
          value={capabilityValue}
          onChange={(e) => setCapabilityValue(e.target.value)}
          placeholder="true, false, 42, ON, or JSON"
          disabled={!canControl}
          fullWidth
          size="small"
        />

        {renderCapabilityOptions(c)}

        <Button
          type="submit"
          variant="outlined"
          color="primary"
          disabled={!canControl || commandMutation.isPending}
          fullWidth
        >
          {commandMutation.isPending ? 'Dispatching…' : 'Send raw command'}
        </Button>
      </Stack>

      {commandFeedback ? (
        <Alert severity="info" sx={{ mt: 2 }}>
          {commandFeedback}
        </Alert>
      ) : null}
    </DiagnosticsBlock>
  )
}

function renderRecentCommands(c: PhysicalPageFull) {
  const { detail } = c
  if (!(detail.recentCommands.length > 0)) return null
  return (
    <DiagnosticsBlock id="recent-commands" title="Recent commands" count={detail.recentCommands.length}>
      <RecentCommandsList commands={detail.recentCommands} capabilities={detail.availabilityDescriptor?.capabilities} logicalDeviceId={detail.logicalDeviceId} />
    </DiagnosticsBlock>
  )
}

function renderUnmapped(c: PhysicalPageFull) {
  const { canControl, controlPanelDevice, detail } = c
  if (!(controlPanelDevice.unmappedProperties && controlPanelDevice.unmappedProperties.length > 0)) return null
  return (
    <DiagnosticsBlock
      id="unmapped-properties"
      title="Unmapped properties"
      count={controlPanelDevice.unmappedProperties.length}
    >
      <DeviceCommandTargetProvider layer="physical" logicalDeviceId={detail.logicalDeviceId} critical={null}>
        <UnmappedPropertyList
          deviceId={controlPanelDevice.id}
          properties={controlPanelDevice.unmappedProperties}
          canControl={canControl}
        />
      </DeviceCommandTargetProvider>
    </DiagnosticsBlock>
  )
}

function renderRawState(c: PhysicalPageFull) {
  const { detail } = c
  return (
    <DiagnosticsBlock id="raw-state" title="Raw state" count={countStateFields(detail.state)}>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
        Captured <Timestamp value={detail.capturedAtUtc} fallback="at an unknown time" />. The payload this source reported, exactly as it arrived.
      </Typography>
      <Box
        component="pre"
        sx={{
          bgcolor: 'surface.inset',
          border: '1px solid',
          borderColor: 'divider',
          borderRadius: 1,
          p: 1.5,
          m: 0,
          fontSize: '0.75rem',
          fontFamily: 'monospace',
          overflowX: 'auto',
        }}
      >
        {formatJson(detail.state)}
      </Box>
    </DiagnosticsBlock>
  )
}

function renderGlance(c: PhysicalPageFull) {
  const { canManageDevices, detail, showDiagnostics } = c
  return (
    <DeviceGlanceCard
      rows={[
        { label: 'Integration', value: detail.pluginDisplayName || detail.pluginTypeId || '—' },
        { label: 'Role', value: detail.isActiveSource ? 'Primary' : 'Secondary' },
        {
          label: 'Last seen',
          value: <Timestamp value={detail.lastSeenAtUtc} fallback="Not reported" />,
          hint: "The time of this device's last report. Source health decays against this.",
        },
        { label: 'Firmware', value: detail.firmwareVersion ?? 'Not reported' },
      ]}
    >
      <Stack sx={{ mt: 1.5, rowGap: 0.5 }}>
        {canManageDevices && (
          <MuiLink
            component={RouterLink}
            to={`/app/logical-devices/${detail.logicalDeviceId}`}
            variant="body2"
            underline="hover"
            color="primary"
            sx={{ display: 'inline-flex', alignItems: 'center', gap: 0.5, fontWeight: 500 }}
          >
            <HubOutlinedIcon sx={{ fontSize: '1rem', opacity: 0.7 }} />
            {`Part of ${detail.logicalDeviceDisplayName}`}
          </MuiLink>
        )}
        <MuiLink
          component={RouterLink}
          to={`/app/logical-devices/${detail.logicalDeviceId}?tab=history`}
          variant="body2"
          underline="hover"
          color="primary"
          sx={{ fontWeight: 500 }}
        >
          History (all sources)
        </MuiLink>
        {showDiagnostics && <MuiLink
          component={RouterLink}
          to={`/app/logical-devices/${detail.logicalDeviceId}?tab=settings#${BASIC_TILE_ANCHOR}`}
          variant="body2"
          underline="hover"
          color="primary"
          sx={{ fontWeight: 500 }}
        >
          Basic tile settings
        </MuiLink>}
      </Stack>
    </DeviceGlanceCard>
  )
}

function renderOverview(c: PhysicalPageFull) {
  const { canControl, controlPanelDevice, detail, isReadOnlyDevice, isTelemetryStale, logicalDeviceQuery } = c
  return (
    <Stack spacing={3}>
      {isTelemetryStale ? (
        <Alert severity="warning" role="status">
          Freshness is {detail.freshness}. Latest state should be treated as historical until the device reports again.
        </Alert>
      ) : null}

      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 8 }}>
          <Paper
            elevation={1}
            component="section"
            aria-label={`${getCategoryName(detail.deviceType)} ${isReadOnlyDevice ? 'readings' : 'controls'}`}
            sx={{ p: 3, height: '100%' }}
          >
            {!canControl && (
              <Alert severity="info" sx={{ mb: 2 }}>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>View only</Typography>
                <Typography variant="body2">This device is read-only for your account.</Typography>
              </Alert>
            )}

            <DeviceControlPanel
              device={controlPanelDevice}
              showExtraInfo
              hideUnmappedProperties
              commandLayer="physical"
              logicalDeviceId={detail.logicalDeviceId}
              criticalCapabilities={
                logicalDeviceQuery.isSuccess
                  ? logicalDeviceQuery.data.availabilityDescriptor?.capabilities ?? NO_CAPABILITIES
                  : 'unknown'
              }
            />
            <Box sx={{ display: 'flex', justifyContent: 'flex-end', mt: 1 }}>
              <InfoTip
                title="Commands sent here address this source, not whichever feed the merged device currently projects."
                label="About commands on this page"
              />
            </Box>
          </Paper>
        </Grid>

        <Grid size={{ xs: 12, lg: 4 }}>
          <Stack spacing={3} sx={{ height: '100%' }}>
            {renderGlance(c)}
            {logicalDeviceQuery.data ? <BasicDeviceActivityCard device={logicalDeviceQuery.data} /> : null}
          </Stack>
        </Grid>
      </Grid>
    </Stack>
  )
}

function renderDiagnostics(c: PhysicalPageFull) {
  return (
    <DiagnosticsSection>
      {renderWorkloadBadge(c)}
      {renderIdentifiers(c)}

      <DiagnosticCapabilitiesBlock device={c.detail} />

      {renderRawState(c)}

      {renderRawCommand(c)}

      {renderRecentCommands(c)}

      {renderUnmapped(c)}
    </DiagnosticsSection>
  )
}

function buildHeaderMenu(c: PhysicalPageFull) {
  const { canManageDevices, detail, rediscovery, removeMutation, setRemoveFeedback, setRemoveConfirmOpen } = c
  if (!canManageDevices) return undefined
  return (close: () => void) => [
    ...(detail.supportsRedescribe === true
      ? [
          <RediscoverMenuItem
            key="rediscover"
            rediscovery={rediscovery}
            logicalDeviceDisplayName={detail.logicalDeviceDisplayName}
            onSelect={close}
          />,
        ]
      : []),
    <Divider key="divider" />,
    <MenuItem
      key="remove"
      disabled={removeMutation.isPending}
      sx={{ color: 'error.main' }}
      onClick={() => {
        close()
        setRemoveFeedback(null)
        setRemoveConfirmOpen(true)
      }}
    >
      Remove source
    </MenuItem>,
  ]
}

function renderHeader(c: PhysicalPageFull) {
  const { canManageDevices, categoryIcon, detail, isTelemetryStale, otherSourceCount, removeMutation, setRenameOpen, showDiagnostics } = c
  return (
    <DeviceHeader
      listLabel="Physical devices"
      listTo="/app/devices"
      title={detail.displayName}
      icon={categoryIcon}
      titleAction={
        canManageDevices ? (
          <Tooltip title="Rename">
            <IconButton
              size="small"
              aria-label={`Rename ${detail.displayName}`}
              data-testid="device-rename-button"
              onClick={() => setRenameOpen(true)}
              disabled={removeMutation.isPending}
              sx={{ flexShrink: 0 }}
            >
              <EditIcon sx={{ fontSize: '1.1rem' }} />
            </IconButton>
          </Tooltip>
        ) : undefined
      }
      status={detail.health}
      details={[
        ...(isTelemetryStale ? [detail.freshness] : []),
        detail.roomName ?? 'Unassigned',
        detail.pluginDisplayName || detail.pluginTypeId || '',
        ...(showDiagnostics && otherSourceCount !== null && otherSourceCount > 0
          ? [detail.isActiveSource ? 'Primary source' : 'Secondary source']
          : []),
        getCategoryName(detail.deviceType),
      ].filter((part) => part !== '')}
      menu={buildHeaderMenu(c)}
    />
  )
}

function renderDialogs(c: PhysicalPageFull) {
  const {
    canManageDevices, renameOpen, setRenameOpen, detail, removeConfirmOpen, setRemoveConfirmOpen, otherSourceCount,
    removeMutation, detailQuery, removalNotices,
  } = c
  return (
    <>
      {canManageDevices && renameOpen && (
        <PhysicalDeviceRenameDialog device={detail} onClose={() => setRenameOpen(false)} />
      )}

      {canManageDevices && (
        <ConfirmDialog
          open={removeConfirmOpen}
          destructive
          title="Remove this source"
          message={buildRemovalMessage(detail.logicalDeviceDisplayName, otherSourceCount)}
          confirmLabel="Remove source permanently"
          cancelLabel="Cancel"
          busy={removeMutation.isPending}
          onConfirm={() => removeMutation.mutate(detailQuery.data?.logicalDeviceId)}
          onCancel={() => setRemoveConfirmOpen(false)}
        >
          <PluginRemovalNotices notices={removalNotices} />
        </ConfirmDialog>
      )}
    </>
  )
}

function renderPage(c: PhysicalPageFull) {
  const { canManageDevices, rediscovery, removeFeedback, setRemoveFeedback, showDiagnostics } = c
  const tabs: DeviceTabSpec[] = [{ id: 'overview', label: 'Overview', content: renderOverview(c) }]
  if (showDiagnostics) tabs.push({ id: 'diagnostics', label: 'Diagnostics', content: renderDiagnostics(c) })

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      {renderHeader(c)}

      {canManageDevices && <RediscoveryResult rediscovery={rediscovery} />}

      {removeFeedback ? (
        <Alert severity="error" role="alert" onClose={() => setRemoveFeedback(null)}>
          {removeFeedback}
        </Alert>
      ) : null}

      {renderDialogs(c)}

      <DeviceTabs tabs={tabs} />
    </Stack>
  )
}

export function PhysicalDeviceDetailPage() {
  const context = usePhysicalDevicePage()
  const { sourceId, detailQuery } = context

  if (!sourceId) return renderMissingSourceId()

  if (detailQuery.error) return renderDetailError(detailQuery.error, detailQuery.refetch)

  if (detailQuery.isPending) return renderDetailLoading()

  const detail = detailQuery.data
  return renderPage({ ...context, ...buildPhysicalPageView(context, detail) })
}
