import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Collapse from '@mui/material/Collapse'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import HelpIcon from '@mui/icons-material/Help'
import type { DeviceHistoryResponse } from '../../../contracts/generated/devices'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, type CapabilityAvailability } from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { formatJson, toTitleCase } from '../../../lib/format'
import { Timestamp } from '../../../lib/Timestamp'
import { queryKeys } from '../../../lib/queryKeys'
import { DeviceCommandTargetProvider } from '../DeviceCommandTargetProvider'
import { DeviceCategory, normalizeDeviceCategory } from '../deviceCategory'
import { getDeclaredCanonicalChannels, resolveChannelLabels } from '../controls/capabilityRendering'
import { UnmappedPropertyList } from '../controls/UnmappedPropertiesPanel'
import { DiagnosticCapabilitiesBlock } from '../controls/DiagnosticCapabilitiesBlock'
import { InfoTip } from '../../../components/InfoTip'
import { countStateFields } from '../components/diagnosticsBlocks'
import { DiagnosticsBlock, DiagnosticsSection } from '../components/DiagnosticsSection'
import { RecentCommandsList } from '../components/RecentCommandsList'
import { RawCommandBlock } from './RawCommandBlock'

function freshnessHelp(device: TypedDeviceDetail): string {
  const category = normalizeDeviceCategory(device.deviceType)
  if (category === DeviceCategory.SmokeCoDetector || category === DeviceCategory.GasDetector) {
    return device.freshnessTtlSecondsOverride != null
      ? 'Set for this device: it is shown as unavailable after a day without a report. Enter 86400, one day, so it does not read as not reporting any sooner, or 0 to remove the window, as you should for a detector that reports only once a day or less.'
      : 'Without a window, Reeve never judges this detector by silence. To watch it, enter 86400, one day: it is then shown as unavailable after a day without a report, so do not set it for a detector that reports only once a day or less.'
  }
  if (device.freshnessTtlSecondsOverride != null) return 'Set for this device. Enter 0 to go back to the default for its type.'
  return device.freshnessTtlSecondsEffective
    ? 'Currently the default for this device type. Enter a value to override it, or 0 to keep using the default.'
    : 'No silence window (judged by availability). Enter a value to give this device one.'
}

export function TypedDeviceDiagnostics({
  typed,
  history,
  canSendRawCommands,
  canManage,
  logicalId,
  logicalFriendlyName,
}: {
  typed: TypedDeviceDetail
  history: DeviceHistoryResponse
  canSendRawCommands: boolean
  canManage: boolean
  logicalId: string
  logicalFriendlyName: string
}) {
  const device = typed

  const queryClient = useQueryClient()

  const [metadataDraft, setMetadataDraft] = useState<{
    capabilityFriendlyNames: Record<string, string>
    criticalCapabilities: Record<string, boolean>
  } | null>(null)
  const [freshnessDraft, setFreshnessDraft] = useState<string | null>(null)
  const [showPropertyLabels, setShowPropertyLabels] = useState(false)
  const [showCriticalCapabilities, setShowCriticalCapabilities] = useState(false)

  const metadataForm = metadataDraft ?? {
    capabilityFriendlyNames: Object.fromEntries(
      device.capabilities.map((c) => [c.capabilityKey, c.friendlyName ?? '']),
    ),
    criticalCapabilities: Object.fromEntries(
      device.availabilityDescriptor?.capabilities
        ?.filter((c) => c.controllable)
        .map((c) => [c.key, c.isCritical]) ?? [],
    ),
  }

  const metadataMutation = useMutation({
    mutationFn: (payload: {
      friendlyName: string
      capabilityFriendlyNames?: Record<string, string | null>
      criticalCapabilities?: Record<string, boolean>
      freshnessTtlSecondsOverride?: number
    }) => apiClient.devices.updateMetadata(logicalId, payload),
    onSuccess: () => {
      setFreshnessDraft(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(logicalId) })
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      setMetadataDraft(null)
    },
  })

  const channelCaps = (device.availabilityDescriptor?.capabilities ?? []).filter(
    (capability): capability is Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }> =>
      capability.kind === CapabilityKind.Channel,
  )
  const channelKeys = channelCaps.flatMap((capability) => {
    const declarations = getDeclaredCanonicalChannels(capability)
    return declarations.map(({ index }) => `${capability.key}[${index}].isOn`)
  })
  const gangPlaceholders = new Map<string, string>()
  for (const capability of channelCaps) {
    const declarations = getDeclaredCanonicalChannels(capability)
    const resolved = resolveChannelLabels(declarations)
    declarations.forEach((entry, position) => {
      gangPlaceholders.set(`${capability.key}[${entry.index}].isOn`, resolved[position])
    })
  }

  const criticalCandidates = (device.availabilityDescriptor?.capabilities ?? []).filter(
    (capability) => capability.controllable,
  )

  function submitMetadata(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    const capabilityFriendlyNames = Object.fromEntries(
      Object.entries(metadataForm.capabilityFriendlyNames).map(([key, value]) => [
        key,
        value.trim() === '' ? null : value.trim(),
      ]),
    )
    metadataMutation.mutate({
      friendlyName: logicalFriendlyName,
      capabilityFriendlyNames,
      criticalCapabilities: metadataForm.criticalCapabilities,
      ...(freshnessDraft === null
        ? {}
        : { freshnessTtlSecondsOverride: Number.isFinite(Number(freshnessDraft)) && freshnessDraft.trim() !== '' ? Number(freshnessDraft) : 0 }),
    })
  }

  const canControl = device.effectiveAccess.canControl && device.isControllable
  const unmapped = device.unmappedProperties ?? []

  return (
    <DiagnosticsSection>
      {canManage && (
        <DiagnosticsBlock id="identifiers" title="Device identifiers" count={2}>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
            Internal ID
          </Typography>
          <Chip
            label={device.id}
            variant="outlined"
            size="small"
            onClick={() => navigator.clipboard.writeText(device.id)}
            sx={{ mt: 0.5, fontFamily: 'monospace', cursor: 'pointer' }}
          />
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1.5 }}>
            Access resolved by
          </Typography>
          <Chip label={toTitleCase(device.effectiveAccess.resolutionSource)} variant="outlined" size="small" sx={{ mt: 0.5 }} />
        </DiagnosticsBlock>
      )}

      <DiagnosticCapabilitiesBlock device={device} />

      <DiagnosticsBlock id="raw-state" title="Raw state" count={countStateFields(device.state)}>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
          Captured <Timestamp value={device.capturedAtUtc} fallback="at an unknown time" />. Latest normalized values.
        </Typography>
        <Box
          component="pre"
          sx={{
            bgcolor: 'surface.inset',
            border: '1px solid',
            borderColor: 'divider',
            borderRadius: 1,
            p: 1.5,
            fontSize: '0.75rem',
            fontFamily: 'monospace',
            overflowX: 'auto',
          }}
        >
          {formatJson(device.state)}
        </Box>
      </DiagnosticsBlock>

      <RawCommandBlock typed={device} canSendRawCommands={canSendRawCommands} logicalId={logicalId} />

      {history.stateEvents.length > 0 && (
        <DiagnosticsBlock id="transitions" title="Transitions" count={history.stateEvents.length}>
          <Stack spacing={0} divider={<Divider />}>
            {history.stateEvents.map((event) => (
              <Box key={event.id} sx={{ display: 'flex', gap: 1, py: 1, flexWrap: 'wrap' }}>
                <Typography variant="caption" color="textPrimary" sx={{ fontWeight: 600, flex: '1 1 120px' }}>
                  {event.stateProperty}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ flex: '1 1 100px' }}>
                  {event.previousValue ?? '—'} → {event.newValue ?? '—'}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ flex: '1 1 80px' }}>
                  {event.eventSource}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ flex: '1 1 140px', textAlign: 'right' }}>
                  <Timestamp value={event.occurredAtUtc} fallback="Not reported" />
                </Typography>
              </Box>
            ))}
          </Stack>
        </DiagnosticsBlock>
      )}

      {device.recentCommands && device.recentCommands.length > 0 && (
        <DiagnosticsBlock id="recent-commands" title="Recent commands" count={device.recentCommands.length}>
          <RecentCommandsList commands={device.recentCommands} capabilities={device.availabilityDescriptor?.capabilities} logicalDeviceId={device.id} />
        </DiagnosticsBlock>
      )}

      {unmapped.length > 0 && (
        <DiagnosticsBlock id="unmapped-properties" title="Unmapped properties" count={unmapped.length}>
          <DeviceCommandTargetProvider layer="logical" logicalDeviceId={null} critical={null}>
            <UnmappedPropertyList deviceId={device.id} properties={unmapped} canControl={canControl} />
          </DeviceCommandTargetProvider>
        </DiagnosticsBlock>
      )}

      {canManage && (
        <DiagnosticsBlock id="labels-metadata" title="Labels and metadata" count={(device.capabilities?.length ?? 0) + channelKeys.length}>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 2 }}>
            These labels are display-only: they do not affect how the device is identified by its integration. The
            device&apos;s own name is edited from Properties above.
          </Typography>
          <Stack spacing={2} component="form" onSubmit={submitMetadata}>
            {((device.capabilities && device.capabilities.length > 0) || channelKeys.length > 0) && (
              <Box>
                <Button
                  variant="text"
                  size="small"
                  onClick={() => setShowPropertyLabels((prev) => !prev)}
                  sx={{ color: 'text.secondary', fontSize: '0.75rem', mb: 1, p: 0, minWidth: 0, textTransform: 'none' }}
                >
                  {showPropertyLabels ? '▲ Hide' : '▼ Show'} property labels
                </Button>
                <Collapse in={showPropertyLabels}>
                  <Stack spacing={2} sx={{ pt: 1, pb: 1 }}>
                    {device.capabilities.map((capability) => (
                      <TextField
                        key={capability.capabilityKey}
                        label={capability.capabilityKey}
                        placeholder={capability.displayName}
                        value={metadataForm.capabilityFriendlyNames[capability.capabilityKey] ?? ''}
                        onChange={(e) =>
                          setMetadataDraft({
                            ...metadataForm,
                            capabilityFriendlyNames: {
                              ...metadataForm.capabilityFriendlyNames,
                              [capability.capabilityKey]: e.target.value,
                            },
                          })
                        }
                        fullWidth
                        size="small"
                      />
                    ))}
                    {channelKeys.map((channelKey) => (
                      <TextField
                        key={channelKey}
                        label={channelKey}
                        placeholder={gangPlaceholders.get(channelKey) ?? ''}
                        value={metadataForm.capabilityFriendlyNames[channelKey] ?? ''}
                        onChange={(e) =>
                          setMetadataDraft({
                            ...metadataForm,
                            capabilityFriendlyNames: {
                              ...metadataForm.capabilityFriendlyNames,
                              [channelKey]: e.target.value,
                            },
                          })
                        }
                        fullWidth
                        size="small"
                      />
                    ))}
                  </Stack>
                </Collapse>
              </Box>
            )}

            {criticalCandidates.length > 0 && (
              <Box>
                <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, mb: 1 }}>
                  <Button
                    variant="text"
                    size="small"
                    onClick={() => setShowCriticalCapabilities((prev) => !prev)}
                    sx={{ color: 'text.secondary', fontSize: '0.75rem', p: 0, minWidth: 0, textTransform: 'none' }}
                  >
                    {showCriticalCapabilities ? '▲ Hide' : '▼ Show'} critical capabilities
                  </Button>
                  <InfoTip
                    title="When on, the web and mobile apps ask you to confirm the exact value before sending this capability's command. Scenes, automations and integrations such as voice assistants are not asked. Off by default."
                    label="About critical capabilities"
                    icon={<HelpIcon fontSize="small" />}
                  />
                </Box>
                <Collapse in={showCriticalCapabilities}>
                  <Stack sx={{ pt: 0.5 }}>
                    {criticalCandidates.map((capability) => (
                      <FormControlLabel
                        key={capability.key}
                        control={
                          <Switch
                            size="small"
                            checked={metadataForm.criticalCapabilities[capability.key] ?? false}
                            onChange={(e) =>
                              setMetadataDraft({
                                ...metadataForm,
                                criticalCapabilities: {
                                  ...metadataForm.criticalCapabilities,
                                  [capability.key]: e.target.checked,
                                },
                              })
                            }
                          />
                        }
                        label={`${capability.label} (${capability.key})`}
                      />
                    ))}
                  </Stack>
                </Collapse>
              </Box>
            )}

            <Box>
              <TextField
                label="Freshness window (seconds)"
                type="number"
                size="small"
                fullWidth
                slotProps={{ htmlInput: { min: 0, max: 86400, 'data-testid': 'freshness-ttl-input' } }}
                value={freshnessDraft ?? (device.freshnessTtlSecondsEffective ? String(device.freshnessTtlSecondsEffective) : '')}
                onChange={(event) => setFreshnessDraft(event.target.value)}
                helperText={freshnessHelp(device)}
              />
            </Box>

            <Button
              type="submit"
              variant="outlined"
              color="primary"
              disabled={metadataMutation.isPending}
            >
              {metadataMutation.isPending ? 'Saving…' : 'Save metadata'}
            </Button>
          </Stack>
        </DiagnosticsBlock>
      )}
    </DiagnosticsSection>
  )
}
