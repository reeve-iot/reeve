import { useId, useState } from 'react'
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
import type { RoomSummaryWidget as RoomSummaryWidgetType } from '../types'
import { computeRoomStatus } from './room/roomAggregates'
import { groupRoomDevices } from './room/roomDeviceGrouping'
import { buildRoomQuickActions, type RoomQuickAction } from './room/roomQuickActions'
import { inferRoomScenes, type RoomSceneRef } from './room/roomScenes'
import { RoomStatusBand } from './room/RoomStatusBand'
import { RoomQuickActions } from './room/RoomQuickActions'
import { RoomDeviceCard } from './room/RoomDeviceCard'
import { describeSceneActivation } from '../../scenes/sceneActivationNotice'
import type { AutomationNotification } from '../../devices/useDeviceRealtimeSync'
import { useAct } from '../../widget-sdk/react/useAct'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface RoomSummaryWidgetProps {
  widget: RoomSummaryWidgetType
}

export function RoomSummaryWidget({ widget }: RoomSummaryWidgetProps) {
  const compact = useMediaQuery(useTheme().breakpoints.down('sm'), { noSsr: true })
  const [showDevices, setShowDevices] = useState(false)
  const devicesId = `room-devices-${useId()}`
  const roomName = widget.label ?? 'room'

  const roomBound = widget.roomId !== ''
  const roomDevices = useWatch(roomBound ? { kind: 'roomDevices', roomId: widget.roomId } : null)
  const rooms = useWatch({ kind: 'rooms' })
  const scenes = useWatch({ kind: 'scenes' })
  const roomDeleted = roomBound && rooms.status === 'ready' && !rooms.value.some((room) => room.id === widget.roomId)
  const { act, isPending } = useAct({ onError: 'notify' })

  const runAction = (action: RoomQuickAction) =>
    act({
      kind: 'deviceCommands',
      commands: action.commands.map(({ deviceId, command }) => ({ deviceId, ...command })),
    })

  const activateScene = (scene: RoomSceneRef) =>
    act(
      { kind: 'activateScene', sceneId: scene.id },
      {
        onSuccess: (result) => {
          const notice = describeSceneActivation(result, 'resident')
          if (notice.severity === 'success') return
          const detail: AutomationNotification = { title: 'Scene', message: notice.message, level: notice.severity, timestamp: new Date().toISOString() }
          window.dispatchEvent(new CustomEvent<AutomationNotification>('reeve:notification', { detail }))
        },
      },
    )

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

  if (roomDevices.status === 'loading') {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (roomDevices.status !== 'ready') {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="error">Failed to load room devices</Alert>
      </Box>
    )
  }

  const devices = roomDevices.value.map((view) => view.model)
  const declaredKeys = new Map(
    roomDevices.value.flatMap((view) => (view.declaredKeys ? [[view.id, view.declaredKeys] as const] : [])),
  )
  const status = computeRoomStatus(devices, declaredKeys)
  const groups = groupRoomDevices(devices)
  const quickActions = buildRoomQuickActions(devices)
  const roomDeviceIds = new Set(devices.map((d) => d.id))
  const roomScenes = inferRoomScenes(scenes.status === 'ready' ? scenes.value : [], roomDeviceIds)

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
            onRunAction={runAction}
            onActivateScene={activateScene}
            disabled={isPending}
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
