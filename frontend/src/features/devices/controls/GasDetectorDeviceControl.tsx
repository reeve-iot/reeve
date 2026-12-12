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

function readGasView(device: TypedGasDetectorDevice) {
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

  return {
    gasDetected: toggleValue(gasEntry) ?? false,
    showConcentration: concentrationEntry !== undefined,
    gasConcentration: numberValue(concentrationEntry),
    concentrationUnit: formatCanonicalUnit(concentrationEntry?.unit) || 'ppm',
    showBattery: batteryEntry !== undefined,
    batteryLevel: numberValue(batteryEntry),
    alarmState: alarmStateEntry?.value?.kind === CapabilityKind.Enum ? (alarmStateEntry.value.text ?? null) : null,
    sensitivity: sensitivityEntry?.value?.kind === CapabilityKind.Enum ? (sensitivityEntry.value.text ?? null) : null,
    showTestMode: testModeEntry !== undefined,
    testMode: toggleValue(testModeEntry),
    fault: faultEntry !== undefined ? toggleValue(faultEntry) : null,
    endOfLife: endOfLifeEntry !== undefined ? toggleValue(endOfLifeEntry) : null,
    muted: mutedEntry !== undefined ? toggleValue(mutedEntry) : null,
    batteryLow: batteryLowEntry !== undefined ? toggleValue(batteryLowEntry) : null,
  }
}

type GasContext = ReturnType<typeof readGasView> & { showExtraInfo: boolean }

function alarmChipColor(alarmState: string): 'error' | 'warning' | 'default' {
  if (alarmState === 'critical') return 'error'
  return alarmState === 'warning' ? 'warning' : 'default'
}

function renderCompact(c: GasContext) {
  const { concentrationUnit, gasConcentration, gasDetected, showConcentration } = c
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

function renderAlarmChips(c: GasContext) {
  const { alarmState, gasDetected, sensitivity } = c
  return (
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
          color={alarmChipColor(alarmState)}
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
  )
}

function renderFlagChips(c: GasContext) {
  const { batteryLow, endOfLife, fault, muted, showTestMode, testMode } = c
  return (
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
  )
}

function renderConcentration(c: GasContext) {
  const { concentrationUnit, gasConcentration, showConcentration } = c
  if (!(showConcentration && gasConcentration != null)) return null
  return (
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
  )
}

function renderBattery(c: GasContext) {
  const { batteryLevel, showBattery, showExtraInfo } = c
  return (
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
  )
}

function renderStatusCard(c: GasContext) {
  const { gasDetected } = c
  return (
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
      {renderAlarmChips(c)}
      {renderFlagChips(c)}
    </Box>
  )
}

export function GasDetectorDeviceControl({ device, compact = false, showExtraInfo = true }: GasDetectorDeviceControlProps) {
  const context = { ...readGasView(device), showExtraInfo }

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={2}>
      {renderStatusCard(context)}

      {renderConcentration(context)}

      {renderBattery(context)}
    </Stack>
  )
}
