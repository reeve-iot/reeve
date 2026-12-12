import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import Button from '@mui/material/Button'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import CloudIcon from '@mui/icons-material/Cloud'
import { useMutation } from '@tanstack/react-query'
import type { TypedSmokeCoDetectorDevice } from '../../../contracts/typedDeviceContracts'
import { CapabilityKind, CanonicalDeviceType, canonicalToggle, type DeviceCommandValue } from '../../../contracts/capabilityAvailability'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { useCommandErrorMeta } from './commandErrorCopy'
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

interface SmokeCoDetectorDisplayProps {
  device: TypedSmokeCoDetectorDevice
  canControl?: boolean
  compact?: boolean
  showExtraInfo?: boolean
}

const SmokeCoDetectorCapabilityKeys = {
  smokeDetected: 'smokecodetector.smokeDetected',
  coDetected: 'smokecodetector.coDetected',
  coPpm: 'smokecodetector.coPpm',
  testMode: 'smokecodetector.testMode',
  batteryLevel: 'smokecodetector.batteryLevel',
  sensitivity: 'smokecodetector.sensitivity',
  alarmState: 'smokecodetector.alarmState',
  endOfLife: 'smokecodetector.endOfLife',
  faultDetected: 'smokecodetector.faultDetected',
  muted: 'smokecodetector.muted',
  batteryLow: 'smokecodetector.batteryLow',
} as const

function getBatteryColor(level: number): string {
  if (level > 50) return 'success.main'
  if (level > 20) return 'warning.main'
  return 'error.main'
}

function readSmokeCoView(device: TypedSmokeCoDetectorDevice, canControl: boolean) {
  const model = buildCapabilityModel(device)

  const smokeEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.smokeDetected)
  const coEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.coDetected)
  const ppmEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.coPpm)
  const testModeEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.testMode)
  const batteryEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.batteryLevel)
  const sensitivityEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.sensitivity)
  const alarmStateEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.alarmState)
  const endOfLifeEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.endOfLife)
  const faultEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.faultDetected)
  const mutedEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.muted)
  const batteryLowEntry = getCapability(model, SmokeCoDetectorCapabilityKeys.batteryLow)

  const hasSmoke = smokeEntry !== undefined
  const hasCo = coEntry !== undefined

  const smokeDetected = toggleValue(smokeEntry) ?? false
  const coDetected = toggleValue(coEntry) ?? false

  const showTestMode = testModeEntry !== undefined

  return {
    hasSmoke,
    hasCo,
    smokeDetected,
    coDetected,
    anyAlarm: (hasSmoke && smokeDetected) || (hasCo && coDetected),
    showTestMode,
    testMode: toggleValue(testModeEntry),
    showPpm: ppmEntry !== undefined,
    coPpm: numberValue(ppmEntry),
    ppmUnit: formatCanonicalUnit(ppmEntry?.unit) || 'ppm',
    showBattery: batteryEntry !== undefined,
    batteryLevel: numberValue(batteryEntry),
    sensitivity: sensitivityEntry?.value?.kind === CapabilityKind.Enum ? (sensitivityEntry.value.text ?? null) : null,
    alarmState: alarmStateEntry?.value?.kind === CapabilityKind.Enum ? (alarmStateEntry.value.text ?? null) : null,
    endOfLife: endOfLifeEntry !== undefined ? toggleValue(endOfLifeEntry) : null,
    fault: faultEntry !== undefined ? toggleValue(faultEntry) : null,
    muted: mutedEntry !== undefined ? toggleValue(mutedEntry) : null,
    batteryLow: batteryLowEntry !== undefined ? toggleValue(batteryLowEntry) : null,
    canTest: canControl && showTestMode && (testModeEntry?.controllable ?? false),
  }
}

function useSmokeCoControl(device: TypedSmokeCoDetectorDevice, canControl: boolean, showExtraInfo: boolean) {
  const view = readSmokeCoView(device, canControl)

  const commandErrorMeta = useCommandErrorMeta()
  const commands = useDeviceCommandTarget()
  const testMutation = useMutation({
    meta: commandErrorMeta,
    mutationFn: (values: DeviceCommandValue[]) =>
      commands.sendCanonicalCommand(device.id, { deviceType: CanonicalDeviceType.SmokeCoDetector, values }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(device.id) })
    },
  })

  const handleTest = () => {
    if (!view.canTest) return
    testMutation.mutate([canonicalToggle(SmokeCoDetectorCapabilityKeys.testMode, !view.testMode)])
  }

  return { ...view, showExtraInfo, handleTest, testPending: testMutation.isPending }
}

type SmokeCoContext = ReturnType<typeof useSmokeCoControl>

function alarmChipColor(alarmState: string): 'error' | 'warning' | 'default' {
  if (alarmState === 'critical') return 'error'
  return alarmState === 'warning' ? 'warning' : 'default'
}

function renderCompact(c: SmokeCoContext) {
  const { anyAlarm, coDetected, coPpm, hasCo, hasSmoke, ppmUnit, showPpm, smokeDetected } = c
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {anyAlarm
        ? <WarningAmberIcon fontSize="small" sx={{ color: 'error.main' }} />
        : <CheckCircleIcon fontSize="small" sx={{ color: 'success.main' }} />
      }
      <Typography
        variant="caption"
        sx={{ fontWeight: 700 }}
        color={anyAlarm ? 'errorText' : 'successText'}
      >
        {anyAlarm ? compactAlarmLabel(hasSmoke, smokeDetected, hasCo, coDetected) : 'Safe'}
        {showPpm && coPpm != null && ` (${formatNumber(coPpm, ppmUnit)})`}
      </Typography>
    </Box>
  )
}

function renderDetectionChips(c: SmokeCoContext) {
  const { coDetected, hasCo, hasSmoke, smokeDetected } = c
  return (
    <Box sx={{ display: 'flex', gap: 1, mt: 0.5, flexWrap: 'wrap', justifyContent: 'center' }}>
      {hasSmoke && (
        <Chip
          label={smokeDetected ? 'Smoke' : 'Smoke clear'}
          size="small"
          color={smokeDetected ? 'error' : 'success'}
          variant={smokeDetected ? 'filled' : 'outlined'}
          sx={{ fontWeight: 700 }}
        />
      )}
      {hasCo && (
        <Chip
          label={coDetected ? 'CO' : 'CO clear'}
          size="small"
          color={coDetected ? 'error' : 'success'}
          variant={coDetected ? 'filled' : 'outlined'}
          sx={{ fontWeight: 700 }}
        />
      )}
    </Box>
  )
}

function renderTestMode(c: SmokeCoContext) {
  const { canTest, handleTest, showTestMode, testMode, testPending } = c
  return (
    <>
      {showTestMode && testMode && (
        <Chip
          label="Test mode"
          size="small"
          color="info"
          variant="outlined"
          sx={{ mt: 1, fontWeight: 700 }}
        />
      )}
      {showTestMode && (
        <Button
          variant="outlined"
          size="small"
          color="info"
          onClick={handleTest}
          disabled={!canTest || testPending}
          data-testid="smoke-test-button"
          sx={{ mt: 0.5 }}
        >
          Test
        </Button>
      )}
    </>
  )
}

function renderStatusChips(c: SmokeCoContext) {
  const { alarmState, batteryLow, endOfLife, fault, muted, sensitivity } = c
  return (
    <Box sx={{ display: 'flex', gap: 1, mt: 0.5, flexWrap: 'wrap', justifyContent: 'center' }}>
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

function renderPpm(c: SmokeCoContext) {
  const { coPpm, ppmUnit, showPpm } = c
  if (!(showPpm && coPpm != null)) return null
  return (
    <Box
      data-testid="co-ppm"
      sx={{
        p: 2.5,
        borderRadius: 2,
        bgcolor: (theme) =>
          coPpm > 50 ? toneTint(theme, 'warning', 'panel') : theme.vars.palette.surface.inset,
        border: '1px solid',
        borderColor: (theme) =>
          coPpm > 50 ? toneTint(theme, 'warning', 'panelBorder') : theme.vars.palette.divider,
        textAlign: 'center',
      }}
    >
      <CloudIcon sx={{ fontSize: '1.5rem', mb: 0.5, color: coPpm > 50 ? 'warning.main' : 'text.secondary' }} />
      <Typography
        variant="h4"
        sx={{ fontWeight: 700 }}
        color={coPpm > 50 ? 'warningText' : 'textPrimary'}
      >
        {formatNumber(coPpm, ppmUnit)}
      </Typography>
      <Typography variant="caption" color="textSecondary">
        CO Concentration
      </Typography>
    </Box>
  )
}

function renderBattery(c: SmokeCoContext) {
  const { batteryLevel, showBattery, showExtraInfo } = c
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1, pb: 1 }}>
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

function renderStatusCard(c: SmokeCoContext) {
  const { anyAlarm } = c
  return (
    <Box
      sx={{
        p: 3,
        borderRadius: 2,
        bgcolor: (theme) => toneTint(theme, anyAlarm ? 'error' : 'success', 'panel'),
        border: '1px solid',
        borderColor: (theme) => toneTint(theme, anyAlarm ? 'error' : 'success', 'panelBorder'),
        textAlign: 'center',
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        gap: 1,
      }}
    >
      {anyAlarm
        ? <WarningAmberIcon sx={{ fontSize: '3rem', color: 'error.main' }} />
        : <CheckCircleIcon sx={{ fontSize: '3rem', color: 'success.main' }} />
      }
      <Typography
        variant="h4"
        sx={{ fontWeight: 900 }}
        color={anyAlarm ? 'errorText' : 'successText'}
      >
        {anyAlarm ? 'ALARM' : 'Safe'}
      </Typography>
      {renderDetectionChips(c)}
      {renderTestMode(c)}
      {renderStatusChips(c)}
    </Box>
  )
}

export function SmokeCoDetectorDisplay({ device, canControl = false, compact = false, showExtraInfo = true }: SmokeCoDetectorDisplayProps) {
  const context = useSmokeCoControl(device, canControl, showExtraInfo)

  if (compact) return renderCompact(context)

  return (
    <Stack spacing={2}>
      {renderStatusCard(context)}

      {renderPpm(context)}

      {renderBattery(context)}
    </Stack>
  )
}

function compactAlarmLabel(hasSmoke: boolean, smoke: boolean, hasCo: boolean, co: boolean): string {
  const active: string[] = []
  if (hasSmoke && smoke) active.push('Smoke')
  if (hasCo && co) active.push('CO')
  return active.length > 0 ? `${active.join('+')} ALARM` : 'ALARM'
}

