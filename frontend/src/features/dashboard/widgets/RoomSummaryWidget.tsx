import { useCallback, useId, useMemo, useState } from 'react'
import { useQuery, useQueries, useMutation, useQueryClient } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Collapse from '@mui/material/Collapse'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import useMediaQuery from '@mui/material/useMediaQuery'
import { useTheme } from '@mui/material/styles'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { SceneResponse } from '../../../contracts/generated/automations'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { basicTypedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { RoomSummaryWidget as RoomSummaryWidgetType } from '../types'
import { computeRoomStatus } from './room/roomAggregates'
import { groupRoomDevices } from './room/roomDeviceGrouping'
import { buildRoomQuickActions, type RoomQuickAction } from './room/roomQuickActions'
import { inferRoomScenes, type RoomSceneRef } from './room/roomScenes'
import { RoomStatusBand } from './room/RoomStatusBand'
import { useDeclaredCapabilityKeys } from './room/useDeclaredCapabilityKeys'
import { RoomQuickActions } from './room/RoomQuickActions'
import { RoomDeviceCard } from './room/RoomDeviceCard'
import { criticalItemsOfCommand } from '../../devices/critical/criticalCommand'
import { confirmCriticalCommand } from '../../devices/critical/criticalConfirmation'
import { pluralize } from '../../../lib/plural'
import { useHasAnyPermission } from '../../auth/authStore'
import { describeSceneActivation } from '../../scenes/sceneActivationNotice'
import type { AutomationNotification } from '../../devices/useDeviceRealtimeSync'

const NO_DEVICES: TypedDeviceSummary[] = []

interface RoomSummaryWidgetProps {
  widget: RoomSummaryWidgetType
}

export function RoomSummaryWidget({ widget }: RoomSummaryWidgetProps) {
  const queryClient = useQueryClient()
  const compact = useMediaQuery(useTheme().breakpoints.down('sm'), { noSsr: true })
  const [showDevices, setShowDevices] = useState(false)
  const devicesId = `room-devices-${useId()}`
  const roomName = widget.label ?? 'room'

  const selectRoomDevices = useCallback(
    (all: TypedDeviceSummary[]) => all.filter((d) => d.roomId === widget.roomId),
    [widget.roomId],
  )
  const { data: devices, isLoading, error } = useQuery({ ...basicTypedDevicesQueryOptions, select: selectRoomDevices })

  const declaredKeys = useDeclaredCapabilityKeys(devices ?? NO_DEVICES)

  const { data: rooms } = useQuery({ queryKey: queryKeys.rooms, queryFn: ({ signal }) => apiClient.rooms.list(signal) })
  const roomBound = widget.roomId !== ''
  const roomDeleted = roomBound && rooms !== undefined && !rooms.some((room) => room.id === widget.roomId)

  const canUseScenes = useHasAnyPermission('scenes.control', 'scenes.manage')
  const { data: sceneSummaries } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
    enabled: canUseScenes,
  })

  const enabledSceneIds = useMemo(
    () => (sceneSummaries ?? []).filter((s) => s.isEnabled).map((s) => s.id),
    [sceneSummaries],
  )

  const sceneDetailQueries = useQueries({
    queries: enabledSceneIds.map((id) => ({
      queryKey: queryKeys.scene(id),
      queryFn: () => apiClient.scenes.get(id),
    })),
  })
  const sceneDetails = sceneDetailQueries
    .map((q) => q.data)
    .filter((s): s is SceneResponse => Boolean(s))

  const runAction = useMutation({
    mutationFn: async (action: RoomQuickAction) => {
      await confirmCriticalCommand(action.commands.flatMap((c) => {
        const device = devices?.find((d) => d.id === c.deviceId)
        const capabilities = device === undefined ? 'unknown' : device.availabilityDescriptor?.capabilities ?? []
        return criticalItemsOfCommand(c.deviceId, { deviceName: device?.friendlyName ?? c.deviceId, capabilities }, c.command.values)
      }))
      const results = await Promise.allSettled(
        action.commands.map((c) => apiClient.devices.sendCanonicalCommand(c.deviceId, c.command)),
      )
      const failed = results.filter((r) => r.status === 'rejected').length
      if (failed > 0) throw new Error(`${failed} of ${pluralize(action.commands.length, 'command')} failed`)
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true, refetchType: 'none' }),
  })

  const activateScene = useMutation({
    mutationFn: (scene: RoomSceneRef) => apiClient.scenes.activate(scene.id),
    onSuccess: (result) => {
      const notice = describeSceneActivation(result, 'resident')
      if (notice.severity === 'success') return
      const detail: AutomationNotification = { title: 'Scene', message: notice.message, level: notice.severity, timestamp: new Date().toISOString() }
      window.dispatchEvent(new CustomEvent<AutomationNotification>('reeve:notification', { detail }))
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true, refetchType: 'none' }),
  })

  if (!roomBound) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="info" data-testid="room-not-set-up">
          This widget is not set up yet. Edit the dashboard to pick a room.
        </Alert>
      </Box>
    )
  }

  if (roomDeleted) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="warning" data-testid="room-deleted">
          This room was deleted. Edit the dashboard to remove this widget or pick another room.
        </Alert>
      </Box>
    )
  }

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (error || !devices) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="error">Failed to load room devices</Alert>
      </Box>
    )
  }

  const status = computeRoomStatus(devices, declaredKeys)
  const groups = groupRoomDevices(devices)
  const quickActions = buildRoomQuickActions(devices)
  const roomDeviceIds = new Set(devices.map((d) => d.id))
  const roomScenes = inferRoomScenes(sceneDetails, roomDeviceIds)

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1.5, p: 1, height: '100%', overflow: 'auto' }}>
      {devices.length === 0 ? (
        <Typography variant="caption" color="textSecondary">
          No devices in this room
        </Typography>
      ) : (
        <>
          <RoomStatusBand status={status} />
          <RoomQuickActions
            actions={quickActions}
            scenes={roomScenes}
            onRunAction={(a) => runAction.mutate(a)}
            onActivateScene={(s) => activateScene.mutate(s)}
            disabled={runAction.isPending || activateScene.isPending}
          />
          {compact && (
            <Button
              variant="outlined"
              color="inherit"
              onClick={() => setShowDevices((v) => !v)}
              aria-expanded={showDevices}
              aria-controls={showDevices ? devicesId : undefined}
              endIcon={showDevices ? <ExpandLessIcon /> : <ExpandMoreIcon />}
              sx={{ minHeight: 44, justifyContent: 'space-between', borderColor: 'divider' }}
            >
              {showDevices ? `Hide ${roomName} devices` : `Show ${roomName} devices (${devices.length})`}
            </Button>
          )}
          <Collapse in={!compact || showDevices} unmountOnExit id={devicesId}>
            <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1.5 }}>
              {groups.map((group) => (
                <Box key={group.key} sx={{ display: 'flex', flexDirection: 'column', gap: 0.75 }}>
                  <Typography variant="subtitle2" sx={{ fontSize: '0.8rem', fontWeight: 600, color: 'text.secondary' }}>
                    {group.label}
                  </Typography>
                  <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))', gap: 1 }}>
                    {group.devices.map((device) => (
                      <RoomDeviceCard key={device.id} device={device} />
                    ))}
                  </Box>
                </Box>
              ))}
            </Box>
          </Collapse>
        </>
      )}
    </Box>
  )
}
