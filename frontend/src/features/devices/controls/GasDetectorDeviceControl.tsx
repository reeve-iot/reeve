import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import GasMeterIcon from '@mui/icons-material/GasMeter'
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
import { isDeviceUnavailable } from '../basic/basicAvailability'
import { detectionOf, isRaisedAlarmState } from '../detection'
import { CompactDetectionVerdict, DetectionChip, DetectionVerdictPanel } from './DetectionVerdict'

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

  const alarmState = alarmStateEntry?.value?.kind === CapabilityKind.Enum ? (alarmStateEntry.value.text ?? null) : null
  const gasDetection = detectionOf(gasEntry === undefined ? [] : [toggleValue(gasEntry)], isDeviceUnavailable(device))

  return {
    gasDetection,
    detection: isRaisedAlarmState(alarmState) ? ('detected' as const) : gasDetection,
    showConcentration: concentrationEntry !== undefined,
    gasConcentration: numberValue(concentrationEntry),
    concentrationUnit: formatCanonicalUnit(concentrationEntry?.unit) || 'ppm',
    showBattery: batteryEntry !== undefined,
    batteryLevel: numberValue(batteryEntry),
    alarmState,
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
  const { concentrationUnit, detection, gasConcentration, showConcentration } = c
  return (
    <CompactDetectionVerdict detection={detection} alarmLabel="GAS ALARM">
      {showConcentration && gasConcentration != null && ` (${formatNumber(gasConcentration, concentrationUnit)})`}
    </CompactDetectionVerdict>
  )
}

function renderAlarmChips(c: GasContext) {
  const { alarmState, gasDetection, sensitivity } = c
  return (
    <Box sx={{ display: 'flex', gap: 1, mt: 0.5, flexWrap: 'wrap', justifyContent: 'center' }}>
      <DetectionChip detection={gasDetection} hazard="Gas" detectedLabel="Gas detected" />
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
  return (
    <DetectionVerdictPanel detection={c.detection} alarmLabel="GAS ALARM">
      {renderAlarmChips(c)}
      {renderFlagChips(c)}
    </DetectionVerdictPanel>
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
