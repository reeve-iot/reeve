import TuneOutlinedIcon from '@mui/icons-material/TuneOutlined'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Typography from '@mui/material/Typography'

import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { DeviceCategory, normalizeDeviceCategory } from '../deviceCategory'
import { UNAVAILABLE_LABEL, useBasicUnavailable } from './basicAvailability'
import { COMMAND_FAILURE_COPY } from './commandFailureCopy'

const CARD_TITLE = 'Control'
const NO_CONTROL_COPY = 'This device has no controls to show.'
const UNAVAILABLE_COPY = 'Controls are turned off until this device reports again.'

const CATEGORIES_WITHOUT_CONTROL: ReadonlySet<string> = new Set([
  DeviceCategory.Unknown,
  DeviceCategory.Coordinator,
])

export interface BasicDeviceControlCardProps {
  device: TypedDeviceSummary
}

export function BasicDeviceControlCard({ device }: BasicDeviceControlCardProps) {
  const unavailable = useBasicUnavailable(device)
  const category = normalizeDeviceCategory(device.deviceType)
  const panelHasNothingToDraw = category === DeviceCategory.Presence && !device.locationSubject
  const hasControl =
    category !== null && !CATEGORIES_WITHOUT_CONTROL.has(category) && !panelHasNothingToDraw
  const panelDimsItself = (device.availability ?? '').trim().toLowerCase() === 'offline'
  const dimsCommands = unavailable && !panelDimsItself && category !== DeviceCategory.Camera

  return (
    <Card variant="outlined" data-testid="basic-control-card">
      <CardContent>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 1 }}>
          <TuneOutlinedIcon fontSize="small" color="action" data-testid="basic-control-icon" />
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 600 }}>
            {CARD_TITLE}
          </Typography>
        </Box>

        {unavailable && (
          <Typography
            variant="body2"
            sx={{ fontWeight: 600 }}
            data-testid="basic-control-unavailable"
          >
            {UNAVAILABLE_LABEL}
          </Typography>
        )}

        {!hasControl && (
          <Typography variant="body2" color="textSecondary">
            {NO_CONTROL_COPY}
          </Typography>
        )}

        {hasControl && (
          <>
            {unavailable && (
              <Typography variant="caption" color="textSecondary" component="p" sx={{ mb: 1 }}>
                {UNAVAILABLE_COPY}
              </Typography>
            )}
            <Box
              data-testid="basic-control-panel"
              sx={dimsCommands ? { opacity: 0.5, pointerEvents: 'none' } : undefined}
            >
              <DeviceControlPanel
                device={device}
                canControl={device.effectiveAccess.canControl && !unavailable}
                dimCameraCommands={unavailable}
                showExtraInfo={false}
                showAvailabilityChrome={false}
                commandErrorCopy={COMMAND_FAILURE_COPY}
                areaNameEditing="edit-mode"
              />
            </Box>
          </>
        )}
      </CardContent>
    </Card>
  )
}
