import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import GasMeterIcon from '@mui/icons-material/GasMeter'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import type { TypedGasDetectorDevice } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import {
  buildCapabilityModel,
  getCapability,
  numberValue,
  toggleValue,
  formatCanonicalToken,
  formatCanonicalUnit,
} from './capabilityRendering'
import { cssPercentLength, formatNumber } from '../../../lib/formatNumber'
import { toneTint } from '../../ui/tone'

interface GasDetectorDeviceControlProps {
  device: TypedGasDetectorDevice
  compact?: boolean
  showExtraInfo?: boolean
}

const GasDetectorCapabilityKeys = {
  gasDetected: 'gasdetector.gasDetected',
  gasConcentration: 'gasdetector.gasConcentration',
  alarmState: 'gasdetector.alarmState',
  sensitivity: 'gasdetector.sensitivity',
  testMode: 'gasdetector.testMode',
  batteryLevel: 'gasdetector.batteryLevel',
  batteryLow: 'gasdetector.batteryLow',
  fault: 'gasdetector.faultDetected',
  endOfLife: 'gasdetector.endOfLife',
  muted: 'gasdetector.muted',
} as const

function getBatteryColor(level: number): string {
  if (level > 50) return 'success.main'
  if (level > 20) return 'warning.main'
  return 'error.main'
}

export function GasDetectorDeviceControl({ device, compact = false, showExtraInfo = true }: GasDetectorDeviceControlProps) {
  const model = buildCapabilityModel(device)

  const gasEntry = getCapability(model, GasDetectorCapabilityKeys.gasDetected)
  const concentrationEntry = getCapability(model, GasDetectorCapabilityKeys.gasConcentration)
  const alarmStateEntry = getCapability(model, GasDetectorCapabilityKeys.alarmState)
  const sensitivityEntry = getCapability(model, GasDetectorCapabilityKeys.sensitivity)
  const testModeEntry = getCapability(model, GasDetectorCapabilityKeys.testMode)
  const batteryEntry = getCapability(model, GasDetectorCapabilityKeys.batteryLevel)
  const batteryLowEntry = getCapability(model, GasDetectorCapabilityKeys.batteryLow)
  const faultEntry = getCapability(model, GasDetectorCapabilityKeys.fault)
  const endOfLifeEntry = getCapability(model, GasDetectorCapabilityKeys.endOfLife)
  const mutedEntry = getCapability(model, GasDetectorCapabilityKeys.muted)

  const gasDetected = toggleValue(gasEntry) ?? false

  const showConcentration = concentrationEntry !== undefined
  const gasConcentration = numberValue(concentrationEntry)
  const concentrationUnit = formatCanonicalUnit(concentrationEntry?.unit) || 'ppm'
  const showBattery = batteryEntry !== undefined
  const batteryLevel = numberValue(batteryEntry)
  const alarmState = alarmStateEntry?.value?.kind === CapabilityKind.Enum ? (alarmStateEntry.value.text ?? null) : null
  const sensitivity = sensitivityEntry?.value?.kind === CapabilityKind.Enum ? (sensitivityEntry.value.text ?? null) : null
  const showTestMode = testModeEntry !== undefined
  const testMode = toggleValue(testModeEntry)
  const fault = faultEntry !== undefined ? toggleValue(faultEntry) : null
  const endOfLife = endOfLifeEntry !== undefined ? toggleValue(endOfLifeEntry) : null
  const muted = mutedEntry !== undefined ? toggleValue(mutedEntry) : null
  const batteryLow = batteryLowEntry !== undefined ? toggleValue(batteryLowEntry) : null

  if (compact) {
    return (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {gasDetected
          ? <WarningAmberIcon fontSize="small" sx={{ color: 'error.main' }} />
          : <CheckCircleIcon fontSize="small" sx={{ color: 'success.main' }} />
        }
        <Typography
          variant="caption"
          sx={{ fontWeight: 700 }}
          color={gasDetected ? 'errorText' : 'successText'}
        >
          {gasDetected ? 'GAS ALARM' : 'Safe'}
          {showConcentration && gasConcentration != null && ` (${formatNumber(gasConcentration, concentrationUnit)})`}
        </Typography>
      </Box>
    )
  }

  return (
    <Stack spacing={2}>
      <Box
        sx={{
          p: 3,
          borderRadius: 2,
          bgcolor: (theme) => toneTint(theme, gasDetected ? 'error' : 'success', 'panel'),
          border: '1px solid',
          borderColor: (theme) => toneTint(theme, gasDetected ? 'error' : 'success', 'panelBorder'),
          textAlign: 'center',
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          gap: 1,
        }}
      >
        {gasDetected
          ? <WarningAmberIcon sx={{ fontSize: '3rem', color: 'error.main' }} />
          : <CheckCircleIcon sx={{ fontSize: '3rem', color: 'success.main' }} />
        }
        <Typography
          variant="h4"
          sx={{ fontWeight: 900 }}
          color={gasDetected ? 'errorText' : 'successText'}
        >
          {gasDetected ? 'GAS ALARM' : 'Safe'}
        </Typography>
        <Box sx={{ display: 'flex', gap: 1, mt: 0.5, flexWrap: 'wrap', justifyContent: 'center' }}>
          <Chip
            label={gasDetected ? 'Gas detected' : 'Gas clear'}
            size="small"
            color={gasDetected ? 'error' : 'success'}
            variant={gasDetected ? 'filled' : 'outlined'}
            sx={{ fontWeight: 700 }}
          />
          {alarmState && (
            <Chip
              data-testid="alarm-state"
              label={formatCanonicalToken(alarmState)}
              size="small"
              color={alarmState === 'critical' ? 'error' : alarmState === 'warning' ? 'warning' : 'default'}
              variant="outlined"
              sx={{ fontWeight: 700 }}
            />
          )}
          {sensitivity && (
            <Chip
              data-testid="sensitivity"
              label={`Sensitivity: ${formatCanonicalToken(sensitivity)}`}
              size="small"
              color="default"
              variant="outlined"
              sx={{ fontWeight: 700 }}
            />
          )}
        </Box>
        <Box sx={{ display: 'flex', gap: 1, mt: 0.5, flexWrap: 'wrap', justifyContent: 'center' }}>
          {showTestMode && testMode && (
            <Chip label="Test mode" size="small" color="info" variant="outlined" sx={{ fontWeight: 700 }} />
          )}
          {fault && (
            <Chip label="Fault" size="small" color="warning" variant="outlined" sx={{ fontWeight: 700 }} />
          )}
          {endOfLife && (
            <Chip label="End of life" size="small" color="warning" variant="outlined" sx={{ fontWeight: 700 }} />
          )}
          {muted && (
            <Chip label="Muted" size="small" color="default" variant="outlined" sx={{ fontWeight: 700 }} />
          )}
          {batteryLow && (
            <Chip label="Low battery" size="small" color="warning" variant="outlined" sx={{ fontWeight: 700 }} />
          )}
        </Box>
      </Box>

      {showConcentration && gasConcentration != null && (
        <Box
          data-testid="gas-concentration"
          sx={{
            p: 2.5,
            borderRadius: 2,
            bgcolor: (theme) =>
              gasConcentration > 50 ? toneTint(theme, 'warning', 'panel') : theme.vars.palette.surface.inset,
            border: '1px solid',
            borderColor: (theme) =>
              gasConcentration > 50 ? toneTint(theme, 'warning', 'panelBorder') : theme.vars.palette.divider,
            textAlign: 'center',
          }}
        >
          <GasMeterIcon sx={{ fontSize: '1.5rem', mb: 0.5, color: gasConcentration > 50 ? 'warning.main' : 'text.secondary' }} />
          <Typography
            variant="h4"
            sx={{ fontWeight: 700 }}
            color={gasConcentration > 50 ? 'warningText' : 'textPrimary'}
          >
            {formatNumber(gasConcentration, concentrationUnit)}
          </Typography>
          <Typography variant="caption" color="textSecondary">
            Gas concentration
          </Typography>
        </Box>
      )}

      <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
        {showExtraInfo && showBattery && batteryLevel != null && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5, px: 0.5 }}>
            <Typography variant="caption" color="textSecondary" sx={{ width: 60 }}>
              Battery
            </Typography>
            <Box sx={{ flex: 1, height: 8, borderRadius: 4, bgcolor: 'divider', overflow: 'hidden' }}>
              <Box
                sx={{
                  height: '100%',
                  width: cssPercentLength(batteryLevel),
                  borderRadius: 4,
                  bgcolor: getBatteryColor(batteryLevel),
                  transition: 'width 0.3s',
                }}
              />
            </Box>
            <Typography variant="caption" sx={{ fontWeight: 700, color: getBatteryColor(batteryLevel) }}>
              {formatNumber(batteryLevel, 'percent')}
            </Typography>
          </Box>
        )}
      </Box>
    </Stack>
  )
}
