import type { ReactNode } from 'react'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Typography from '@mui/material/Typography'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import HelpOutlinedIcon from '@mui/icons-material/HelpOutlined'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { toneTint } from '../../ui/tone'
import { UNKNOWN_DETECTION_LABEL, type Detection, type Verdict } from '../detection'

const LOOK = {
  detected: { Icon: WarningAmberIcon, iconColor: 'error.main', textColor: 'errorText', tone: 'error' },
  warning: { Icon: WarningAmberIcon, iconColor: 'warning.main', textColor: 'warningText', tone: 'warning' },
  clear: { Icon: CheckCircleIcon, iconColor: 'success.main', textColor: 'successText', tone: 'success' },
  unknown: { Icon: HelpOutlinedIcon, iconColor: 'text.secondary', textColor: 'textSecondary', tone: null },
  undeclared: { Icon: null, iconColor: 'text.secondary', textColor: 'textSecondary', tone: null },
} as const satisfies Record<Verdict, unknown>

function verdictLabel(detection: Verdict, alarmLabel: string): string | null {
  switch (detection) {
    case 'detected':
      return alarmLabel
    case 'warning':
      return 'Warning'
    case 'clear':
      return 'Safe'
    case 'unknown':
      return UNKNOWN_DETECTION_LABEL
    case 'undeclared':
      return null
  }
}

interface DetectionVerdictProps {
  detection: Verdict
  alarmLabel: string
  children?: ReactNode
}

export function CompactDetectionVerdict({ detection, alarmLabel, children }: DetectionVerdictProps) {
  const { Icon, iconColor, textColor } = LOOK[detection]
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
      {Icon && <Icon fontSize="small" sx={{ color: iconColor }} />}
      <Typography variant="caption" sx={{ fontWeight: 700 }} color={textColor}>
        {verdictLabel(detection, alarmLabel)}
        {children}
      </Typography>
    </Box>
  )
}

export function DetectionVerdictPanel({ detection, alarmLabel, children }: DetectionVerdictProps) {
  const { Icon, iconColor, textColor, tone } = LOOK[detection]
  const label = verdictLabel(detection, alarmLabel)
  return (
    <Box
      sx={{
        p: 3,
        borderRadius: 2,
        bgcolor: (theme) => (tone === null ? theme.vars.palette.surface.inset : toneTint(theme, tone, 'panel')),
        border: '1px solid',
        borderColor: (theme) => (tone === null ? theme.vars.palette.divider : toneTint(theme, tone, 'panelBorder')),
        textAlign: 'center',
        display: 'flex',
        flexDirection: 'column',
        alignItems: 'center',
        gap: 1,
      }}
    >
      {Icon && <Icon sx={{ fontSize: '3rem', color: iconColor }} />}
      {label !== null && (
        <Typography variant="h4" sx={{ fontWeight: 900 }} color={textColor}>
          {label}
        </Typography>
      )}
      {children}
    </Box>
  )
}

interface DetectionChipProps {
  detection: Detection
  hazard: string
  detectedLabel: string
}

export function DetectionChip({ detection, hazard, detectedLabel }: DetectionChipProps) {
  if (detection === 'undeclared') return null
  const detected = detection === 'detected'
  return (
    <Chip
      label={detected ? detectedLabel : `${hazard} ${detection}`}
      size="small"
      color={LOOK[detection].tone ?? 'default'}
      variant={detected ? 'filled' : 'outlined'}
      sx={{ fontWeight: 700 }}
    />
  )
}
