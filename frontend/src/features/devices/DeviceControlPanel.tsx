import { useMemo } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Typography from '@mui/material/Typography'
import { getHealthTone } from '../ui/statusTone'
import type {
  TypedAlarmControlPanelDevice,
  TypedCameraDevice,
  TypedClimateDevice,
  TypedCoverDevice,
  TypedDeviceDetail,
  TypedFanDevice,
  TypedHumidifierDevice,
  TypedLightDevice,
  TypedLockDevice,
  TypedMediaPlayerDevice,
  TypedOutletDevice,
  TypedGasDetectorDevice,
  TypedSceneControllerDevice,
  TypedSensorDevice,
  TypedSirenDevice,
  TypedChimeDevice,
  TypedApplianceDevice,
  TypedAirPurifierDevice,
  TypedEvChargerDevice,
  TypedSmokeCoDetectorDevice,
  TypedSwitchDevice,
  TypedVacuumDevice,
  TypedValveDevice,
  TypedWaterHeaterDevice,
} from '../../contracts/typedDeviceContracts'
import type { CapabilityAvailability } from '../../contracts/capabilityAvailability'
import type { CriticalScope } from './critical/criticalCommand'
import type { ResidentFacingErrorCopy } from '../../lib/queryClient'
import { CommandErrorCopyContext } from './controls/commandErrorCopy'
import type { DeviceCommandTarget } from './commandTarget'
import { DeviceCommandTargetProvider } from './DeviceCommandTargetProvider'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'
import { isUnreachable, UNAVAILABLE_LABEL } from './basic/basicAvailability'
import { SwitchDeviceControl } from './controls/SwitchDeviceControl'
import { LightDeviceControl } from './controls/LightDeviceControl'
import { PlugDeviceControl } from './controls/PlugDeviceControl'
import { ClimateDeviceControl } from './controls/ClimateDeviceControl'
import { TemperatureSensorDisplay } from './controls/TemperatureSensorDisplay'
import { CoverDeviceControl } from './controls/CoverDeviceControl'
import { LockDeviceControl } from './controls/LockDeviceControl'
import { FanDeviceControl } from './controls/FanDeviceControl'
import { SmokeCoDetectorDisplay } from './controls/SmokeCoDetectorDisplay'
import { GasDetectorDeviceControl } from './controls/GasDetectorDeviceControl'
import { ValveDeviceControl } from './controls/ValveDeviceControl'
import { SirenDeviceControl } from './controls/SirenDeviceControl'
import { ChimeDeviceControl } from './controls/ChimeDeviceControl'
import { ApplianceDeviceControl } from './controls/ApplianceDeviceControl'
import { AirPurifierDeviceControl } from './controls/AirPurifierDeviceControl'
import { EvChargerDeviceControl } from './controls/EvChargerDeviceControl'
import { HumidifierDeviceControl } from './controls/HumidifierDeviceControl'
import { WaterHeaterDeviceControl } from './controls/WaterHeaterDeviceControl'
import { VacuumDeviceControl } from './controls/VacuumDeviceControl'
import { MediaPlayerDeviceControl } from './controls/MediaPlayerDeviceControl'
import { AlarmControlPanelDeviceControl } from './controls/AlarmControlPanelDeviceControl'
import { SceneControllerDeviceControl } from './controls/SceneControllerDeviceControl'
import { CameraDeviceControl } from './controls/CameraDeviceControl'
import { UnmappedPropertiesPanel } from './controls/UnmappedPropertiesPanel'
import { PresenceDeviceMap } from './controls/PresenceDeviceMap'
import { useAuthStore, useCanSeeHouseholdLocations } from '../auth/authStore'
import type { Device } from './deviceStore'

interface DeviceControlPanelProps {
  device: Device & Partial<Pick<TypedDeviceDetail, 'unmappedProperties'>>
  canControl?: boolean
  compact?: boolean
  showExtraInfo?: boolean
  hideUnmappedProperties?: boolean
  showAvailabilityChrome?: boolean
  showOfflineBadge?: boolean
  commandErrorCopy?: ResidentFacingErrorCopy
  commandLayer?: 'logical' | 'physical'
  logicalDeviceId?: string
  dimCameraCommands?: boolean
  collapsiblePreview?: boolean
  liveOnDemand?: boolean
  areaNameEditing?: 'pencils' | 'edit-mode'
  criticalCapabilities?: readonly CapabilityAvailability[] | 'unknown'
  commandTarget?: DeviceCommandTarget
}

const NO_CAPABILITIES: readonly CapabilityAvailability[] = []

const DRAWN_WITHOUT_STATE: ReadonlySet<string> = new Set([
  DeviceCategory.Camera,
  DeviceCategory.SceneController,
  DeviceCategory.Presence,
])

function toneToChipColor(tone: ReturnType<typeof getHealthTone>): 'success' | 'warning' | 'error' | 'info' | 'default' {
  switch (tone) {
    case 'success': return 'success'
    case 'warning': return 'warning'
    case 'danger': return 'error'
    case 'info': return 'info'
    default: return 'default'
  }
}

function OfflineNotice({ availability, showBadge, hasState }: { availability: string; showBadge: boolean; hasState: boolean }) {
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 1 }}>
      {showBadge && (
        <Chip label="Offline" size="small" color={toneToChipColor(getHealthTone(availability))} data-testid="offline-badge" />
      )}
      {hasState && (
        <Typography variant="caption" color="textDisabled">
          Last state shown — device is unreachable
        </Typography>
      )}
    </Box>
  )
}

export function DeviceControlPanel({
  device: given,
  canControl: canControlProp,
  compact = false,
  showExtraInfo = true,
  hideUnmappedProperties = false,
  showAvailabilityChrome = true,
  showOfflineBadge = true,
  commandErrorCopy,
  commandLayer,
  logicalDeviceId,
  dimCameraCommands = false,
  collapsiblePreview = false,
  liveOnDemand = false,
  areaNameEditing,
  criticalCapabilities,
  commandTarget,
}: DeviceControlPanelProps) {
  const reachable = commandLayer === 'physical' || !isUnreachable(given.availability)
  const nothingKnown = !reachable && given.canonicalState == null
  const category = normalizeDeviceCategory(given.deviceType)
  const device = nothingKnown && category === DeviceCategory.Camera ? { ...given, availabilityDescriptor: null } : given
  const drawsNothing = nothingKnown && !(category !== null && DRAWN_WITHOUT_STATE.has(category))
  const canControl = reachable && (canControlProp ?? (('effectiveAccess' in device) ? device.effectiveAccess.canControl : false))
  const isOffline = device.availability.toLowerCase() === 'offline'
  const currentUser = useAuthStore((state) => state.user)
  const canSeeOtherUsers = useCanSeeHouseholdLocations()
  const isCamera = category === DeviceCategory.Camera
  const capabilities = criticalCapabilities ?? device.availabilityDescriptor?.capabilities ?? NO_CAPABILITIES
  const critical = useMemo<CriticalScope>(
    () => ({ deviceName: device.friendlyName, capabilities }),
    [device.friendlyName, capabilities],
  )
  const content = (() => {
    if (drawsNothing) return null
    switch (category) {
      case DeviceCategory.Switch:
        return (
          <SwitchDeviceControl
            device={device as TypedSwitchDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Light:
        return (
          <LightDeviceControl
            device={device as TypedLightDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Outlet:
        return (
          <PlugDeviceControl
            device={device as TypedOutletDevice}
            canControl={canControl}
            compact={compact}
            showExtraInfo={showExtraInfo}
          />
        )
      case DeviceCategory.Climate:
        return (
          <ClimateDeviceControl
            device={device as TypedClimateDevice}
            canControl={canControl}
            compact={compact}
            showExtraInfo={showExtraInfo}
          />
        )
      case DeviceCategory.Sensor:
        return (
          <TemperatureSensorDisplay
            device={device as TypedSensorDevice}
            compact={compact}
            showExtraInfo={showExtraInfo}
          />
        )
      case DeviceCategory.Cover:
        return (
          <CoverDeviceControl
            device={device as TypedCoverDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Lock:
        return (
          <LockDeviceControl
            device={device as TypedLockDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Fan:
        return (
          <FanDeviceControl
            device={device as TypedFanDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.SmokeCoDetector:
        return (
          <SmokeCoDetectorDisplay
            device={device as TypedSmokeCoDetectorDevice}
            compact={compact}
            canControl={canControl}
          />
        )
      case DeviceCategory.GasDetector:
        return (
          <GasDetectorDeviceControl
            device={device as TypedGasDetectorDevice}
            compact={compact}
            showExtraInfo={showExtraInfo}
          />
        )
      case DeviceCategory.Valve:
        return (
          <ValveDeviceControl
            device={device as TypedValveDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Chime:
        return (
          <ChimeDeviceControl
            device={device as TypedChimeDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Appliance:
        return (
          <ApplianceDeviceControl
            device={device as TypedApplianceDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.AirPurifier:
        return (
          <AirPurifierDeviceControl
            device={device as TypedAirPurifierDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.EvCharger:
        return (
          <EvChargerDeviceControl
            device={device as TypedEvChargerDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Siren:
        return (
          <SirenDeviceControl
            device={device as TypedSirenDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Humidifier:
        return (
          <HumidifierDeviceControl
            device={device as TypedHumidifierDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.WaterHeater:
        return (
          <WaterHeaterDeviceControl
            device={device as TypedWaterHeaterDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.Vacuum:
        return (
          <VacuumDeviceControl
            device={device as TypedVacuumDevice}
            canControl={canControl}
            compact={compact}
            areaNameEditing={areaNameEditing}
          />
        )
      case DeviceCategory.MediaPlayer:
        return (
          <MediaPlayerDeviceControl
            device={device as TypedMediaPlayerDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.AlarmControlPanel:
        return (
          <AlarmControlPanelDeviceControl
            device={device as TypedAlarmControlPanelDevice}
            canControl={canControl}
            compact={compact}
          />
        )
      case DeviceCategory.SceneController:
        return (
          <SceneControllerDeviceControl
            device={device as TypedSceneControllerDevice}
            compact={compact}
            showExtraInfo={showExtraInfo}
          />
        )
      case DeviceCategory.Camera:
        return (
          <CameraDeviceControl
            device={device as TypedCameraDevice}
            canControl={canControl}
            compact={compact}
            dimCommands={isOffline || dimCameraCommands}
            collapsiblePreview={collapsiblePreview}
            liveOnDemand={liveOnDemand}
          />
        )
      case DeviceCategory.Presence: {
        const subject = device.locationSubject
        if (!subject || compact) return null
        return (
          <PresenceDeviceMap
            locationSubject={subject}
            canSeeOtherUsers={canSeeOtherUsers}
            isOwnDevice={subject.userId === currentUser?.id}
          />
        )
      }
      default:
        if (compact) return null
        return (
          <Box sx={{ textAlign: 'center', py: 2 }}>
            <Typography variant="body2" color="textSecondary">
              No specialized UI for this device type ({device.deviceType}).
            </Typography>
          </Box>
        )
    }
  })()

  return (
    <DeviceCommandTargetProvider
      layer={commandLayer ?? 'logical'}
      logicalDeviceId={logicalDeviceId ?? null}
      critical={critical}
      commandTarget={commandTarget}
    >
      <CommandErrorCopyContext.Provider value={commandErrorCopy}>
        <Box>
          {drawsNothing && showAvailabilityChrome && showOfflineBadge && (
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {UNAVAILABLE_LABEL}
            </Typography>
          )}
          {isOffline && !drawsNothing && showAvailabilityChrome && (
            <OfflineNotice
              availability={device.availability}
              showBadge={showOfflineBadge}
              hasState={device.canonicalState != null}
            />
          )}
          <Box sx={isOffline && !isCamera ? { opacity: 0.5, pointerEvents: 'none' } : undefined}>
            {content}
          </Box>
          {showExtraInfo && !hideUnmappedProperties && device.unmappedProperties && device.unmappedProperties.length > 0 && (
            <UnmappedPropertiesPanel
              deviceId={device.id}
              properties={device.unmappedProperties}
              canControl={canControl}
            />
          )}
        </Box>
      </CommandErrorCopyContext.Provider>
    </DeviceCommandTargetProvider>
  )
}

