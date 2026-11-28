import { Link as RouterLink } from 'react-router-dom'
import { Chip, Link, Stack } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import { SEVERITY_TONE } from '../alerts/severity'
import { boxInfo } from './boxCatalog'
import { SYSTEM_BASE_PATH } from './systemTabs'

const RANK = { Info: 0, Warning: 1, Error: 2, Critical: 3 } as const

export function NativeAlertMarks({ alerts, boxId }: { alerts: readonly Alert[]; boxId: string }) {
  if (alerts.length === 0) return null
  const worst = alerts.reduce((a, b) => (RANK[b.severity] > RANK[a.severity] ? b : a)).severity
  return (
    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', display: 'inline-flex', verticalAlign: 'middle', ml: 1 }} data-testid={`native-alert-${alerts[0].id}`}>
      <Chip size="small" color={SEVERITY_TONE[worst]} variant={worst === 'Critical' ? 'filled' : 'outlined'} label={`Alert · ${worst}`} aria-label={`Open alert: ${worst}`} />
      <Link component={RouterLink} variant="body2" to={`${SYSTEM_BASE_PATH}/alerts?box=${boxInfo(boxId).area}`}>
        {alerts.length > 1 ? `${alerts.length} alerts` : 'Alert'}
      </Link>
    </Stack>
  )
}
