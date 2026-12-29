import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Divider from '@mui/material/Divider'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useState } from 'react'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import {
  type MatterBridgeExposableDevice,
  type MatterBridgeOnOffKind,
  matterBridgeOnOffKindSchema,
} from '../../../contracts/matterBridgeContracts'
import { useCanManageIntegrations } from '../../auth/authStore'
import { MatterBridgeShell } from './shared'
import { formatDeviceType } from './format'
import { MatterBridgeScenesSection } from './MatterBridgeScenesSection'

function ExportedNameField({
  device,
  disabled,
  onSave,
}: {
  device: MatterBridgeExposableDevice
  disabled: boolean
  onSave: (exportedName: string | null) => void
}) {
  const persisted = device.exportedName ?? ''
  const [value, setValue] = useState(persisted)

  const commit = () => {
    const trimmed = value.trim()
    if (trimmed === persisted) {
      return
    }
    onSave(trimmed.length === 0 ? null : trimmed)
  }

  return (
    <TextField
      size="small"
      value={value}
      disabled={disabled}
      placeholder={device.friendlyName}
      slotProps={{ htmlInput: { 'aria-label': `Name in Matter for ${device.friendlyName}`, maxLength: 200 } }}
      sx={{ width: { xs: 'auto', md: 220 }, flex: { xs: 1, md: 'none' }, minWidth: 0 }}
      onChange={(event) => setValue(event.target.value)}
      onBlur={commit}
      onKeyDown={(event) => {
        if (event.key === 'Enter') {
          commit()
        }
      }}
    />
  )
}

const ON_OFF_KIND_LABEL: Record<MatterBridgeOnOffKind, string> = { light: 'Light', plug: 'Plug', switch: 'Wall switch' }

const TYPE_DEFAULT_KIND: Record<string, MatterBridgeOnOffKind> = { Switch: 'switch', Outlet: 'plug' }

const hasOnOffKindChoice = (device: MatterBridgeExposableDevice) => device.deviceType in TYPE_DEFAULT_KIND

function autoLabel(device: MatterBridgeExposableDevice): string {
  const kind = device.autoOnOffKind ?? TYPE_DEFAULT_KIND[device.deviceType]
  return `Auto (${ON_OFF_KIND_LABEL[kind]}${device.autoFollowsShowsAs ? ', from Shows as' : ''})`
}

function OnOffKindSelect({
  device,
  disabled,
  onSave,
}: {
  device: MatterBridgeExposableDevice
  disabled: boolean
  onSave: (onOffKind: MatterBridgeOnOffKind | null) => void
}) {
  return (
    <Select
      size="small"
      displayEmpty
      value={device.onOffKind ?? ''}
      disabled={disabled}
      SelectDisplayProps={{ 'aria-label': `Exported as for ${device.friendlyName}` }}
      sx={{ width: { xs: '100%', sm: 'auto' }, minWidth: { sm: 215 } }}
      onChange={(event) => {
        const parsed = matterBridgeOnOffKindSchema.safeParse(event.target.value)
        onSave(parsed.success ? parsed.data : null)
      }}
    >
      <MenuItem value="">{autoLabel(device)}</MenuItem>
      <MenuItem value="light">Light</MenuItem>
      <MenuItem value="plug">Plug</MenuItem>
      <MenuItem value="switch">Wall switch</MenuItem>
    </Select>
  )
}

export function MatterBridgeDevicesPage() {
  const queryClient = useQueryClient()
  const canManage = useCanManageIntegrations()
  const devicesQuery = useQuery({
    queryKey: queryKeys.matterBridge.devices,
    queryFn: ({ signal }) => apiClient.matterBridge.getDevices(signal),
  })

  const exposureMutation = useMutation({
    mutationFn: ({ id, isExposed }: { id: string; isExposed: boolean }) =>
      apiClient.matterBridge.setDeviceExposure(id, { isExposed }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.devices })
    },
  })

  const nameMutation = useMutation({
    mutationFn: ({ id, exportedName }: { id: string; exportedName: string | null }) =>
      apiClient.matterBridge.setDeviceName(id, { exportedName }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.devices })
    },
  })

  const onOffKindMutation = useMutation({
    mutationFn: ({ id, onOffKind }: { id: string; onOffKind: MatterBridgeOnOffKind | null }) =>
      apiClient.matterBridge.setDeviceOnOffKind(id, { onOffKind }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.devices })
    },
  })

  const resyncMutation = useMutation({
    mutationFn: apiClient.matterBridge.resync,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.matterBridge.devices })
    },
  })

  const devices = devicesQuery.data?.devices ?? []

  return (
    <MatterBridgeShell
      title="Exposed devices"
      subtitle="Choose which Matter-eligible devices the bridge exposes."
    >
      <Alert severity="info">
        Exposure is a per-device flag (<code>isExposed</code>) that applies to every ecosystem paired with the bridge. The
        name field is Matter-only: leave it blank and the ecosystem sees the device&apos;s Reeve name. Switches and outlets can
        be exported as a light, a plug or a wall switch. Auto exports what the device&apos;s Shows as setting asked for when you last
        chose Auto or pressed Resync; a later change to Shows as reaches Matter only on the next Resync, and the ecosystems then list
        the device again.
      </Alert>

      <Card elevation={1} sx={{ borderRadius: 2 }}>
        <CardContent sx={{ p: 3 }}>
          <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'flex-start', gap: 2 }}>
            <Box>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Eligible devices
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }}>
                Visible to the bridge identity and of an eligible Matter device type.
              </Typography>
            </Box>
            {canManage ? (
              <Button
                variant="outlined"
                size="small"
                disabled={resyncMutation.isPending}
                onClick={() => resyncMutation.mutate()}
              >
                {resyncMutation.isPending ? 'Resyncing…' : 'Resync'}
              </Button>
            ) : null}
          </Stack>

          {resyncMutation.isSuccess && (
            <Alert severity="success" sx={{ mt: 2 }}>Applied Shows as to the Auto devices and re-published the exposure snapshot.</Alert>
          )}
          {resyncMutation.isError && (
            <Alert severity="error" sx={{ mt: 2 }}>{(resyncMutation.error as Error).message}</Alert>
          )}

          {onOffKindMutation.isError && (
            <Alert severity="error" sx={{ mt: 2 }} role="alert">{onOffKindMutation.error.message}</Alert>
          )}

          {devicesQuery.error ? (
            <Alert severity="error" sx={{ mt: 2 }} role="alert">{devicesQuery.error.message}</Alert>
          ) : devicesQuery.isLoading ? (
            <Box sx={{ py: 3, textAlign: 'center' }}>
              <Typography variant="body2" color="textSecondary">Loading devices…</Typography>
            </Box>
          ) : devices.length === 0 ? (
            <Box sx={{ py: 3, textAlign: 'center' }}>
              <Typography variant="body2" color="textSecondary" sx={{ fontWeight: 600 }}>No eligible devices</Typography>
              <Typography variant="body2" color="textSecondary">
                Onboard devices and make sure they are visible to the bridge identity.
              </Typography>
            </Box>
          ) : (
            <Stack spacing={0} divider={<Divider />} sx={{ mt: 1 }}>
              {devices.map((device: MatterBridgeExposableDevice) => (
                <Box
                  key={device.logicalDeviceId}
                  data-testid={`matter-device-${device.logicalDeviceId}`}
                  sx={{
                    py: 1.5,
                    display: 'flex',
                    flexDirection: { xs: 'column', md: 'row' },
                    alignItems: { xs: 'stretch', md: 'center' },
                    justifyContent: 'space-between',
                    gap: 2,
                  }}
                >
                  <Box
                    sx={{
                      minWidth: 0,
                      display: 'grid',
                      columnGap: 1,
                      rowGap: 0.5,
                      alignItems: 'center',
                      justifyContent: { md: 'start' },
                      gridTemplateColumns: { xs: 'minmax(0, 1fr)', md: 'auto auto' },
                      gridTemplateAreas: { xs: '"title" "caption" "kind"', md: '"title kind" "caption caption"' },
                    }}
                  >
                    <Stack direction="row" useFlexGap sx={{ gridArea: 'title', alignItems: 'center', flexWrap: 'wrap', gap: 1 }}>
                      <Typography variant="body2" sx={{ fontWeight: 600, overflowWrap: 'anywhere' }}>{device.friendlyName}</Typography>
                      <Chip label={formatDeviceType(device.deviceType)} size="small" variant="outlined" />
                      {device.isCoordinator && (
                        <Chip label="Coordinator" size="small" color="warning" variant="outlined" />
                      )}
                    </Stack>
                    {hasOnOffKindChoice(device) && (
                      <Box sx={{ gridArea: 'kind', minWidth: 0 }}>
                        <OnOffKindSelect
                          device={device}
                          disabled={!canManage || onOffKindMutation.isPending}
                          onSave={(onOffKind) => onOffKindMutation.mutate({ id: device.logicalDeviceId, onOffKind })}
                        />
                      </Box>
                    )}
                    <Typography variant="caption" color="textSecondary" sx={{ gridArea: 'caption' }}>
                      {device.roomName ?? 'No room'}
                      {device.isCoordinator && ' · per-device Coordinator opt-in'}
                      {hasOnOffKindChoice(device) && !device.onOffKind && device.pendingAutoOnOffKind && ` · Shows as changed · Resync to export as ${ON_OFF_KIND_LABEL[device.pendingAutoOnOffKind]}`}
                    </Typography>
                  </Box>
                  <Stack direction="row" spacing={2} sx={{ alignItems: 'center', minWidth: 0 }}>
                    <ExportedNameField
                      device={device}
                      disabled={!canManage || nameMutation.isPending}
                      onSave={(exportedName) => nameMutation.mutate({ id: device.logicalDeviceId, exportedName })}
                    />
                    <Switch
                      checked={device.isExposed}
                      disabled={!canManage || exposureMutation.isPending}
                      slotProps={{ input: { 'aria-label': `Expose ${device.friendlyName}` } }}
                      onChange={(event) =>
                        exposureMutation.mutate({ id: device.logicalDeviceId, isExposed: event.target.checked })
                      }
                    />
                  </Stack>
                </Box>
              ))}
            </Stack>
          )}
        </CardContent>
      </Card>

      <MatterBridgeScenesSection />
    </MatterBridgeShell>
  )
}
