import { useMemo } from 'react'
import { resolveDeviceCommandTarget, type DeviceCommandTarget } from '../../devices/commandTarget'
import { DeviceControlPanel } from '../../devices/DeviceControlPanel'
import { useWidgetHost } from './WidgetHostContext'
import type { Device } from '../../devices/deviceStore'

interface DevicePanelProps {
  view: { model: Device; canControl: boolean }
  compact?: boolean
  showExtraInfo?: boolean
  collapsiblePreview?: boolean
  liveOnDemand?: boolean
  showOfflineBadge?: boolean
}

export function DevicePanel({ view, compact, showExtraInfo, collapsiblePreview, liveOnDemand, showOfflineBadge }: DevicePanelProps) {
  const host = useWidgetHost()
  const commandTarget = useMemo<DeviceCommandTarget>(
    () => ({
      ...resolveDeviceCommandTarget('logical', null),
      sendCanonicalCommand: (deviceId, { deviceType, values }) =>
        host.act({ kind: 'deviceCommand', deviceId, form: 'typed', deviceType, values }),
      sendCanonicalCommandByValue: (deviceId, { values }) =>
        host.act({ kind: 'deviceCommand', deviceId, form: 'byValue', values }),
      setRawProperties: (deviceId, { properties }) =>
        host.act({ kind: 'deviceCommand', deviceId, form: 'raw', properties }),
    }),
    [host],
  )
  return (
    <DeviceControlPanel
      device={{ ...view.model, unmappedProperties: view.model.details?.unmappedProperties }}
      canControl={view.canControl}
      compact={compact}
      showExtraInfo={showExtraInfo}
      collapsiblePreview={collapsiblePreview}
      liveOnDemand={liveOnDemand}
      showOfflineBadge={showOfflineBadge}
      commandTarget={commandTarget}
    />
  )
}
