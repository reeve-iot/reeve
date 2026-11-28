import type { ReactNode } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import { Divider, Link, Stack, Typography } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import { AlertRow } from '../alerts/AlertRow'
import { boxInfo } from './boxCatalog'
import { SYSTEM_BASE_PATH } from './systemTabs'

export type AlertExtra = (alert: Alert) => ReactNode

export function AlertRows({ alerts, extra }: { alerts: readonly Alert[]; extra?: AlertExtra }) {
  return (
    <Stack divider={<Divider flexItem />} spacing={1.5}>
      {alerts.map((alert) => (
        <Stack key={alert.id} spacing={1} data-testid={`alert-item-${alert.id}`}>
          <AlertRow alert={alert} />
          {extra?.(alert)}
        </Stack>
      ))}
    </Stack>
  )
}

export function AlertsLink({ boxId }: { boxId: string }) {
  return (
    <Typography variant="body2">
      <Link component={RouterLink} to={`${SYSTEM_BASE_PATH}/alerts?box=${boxInfo(boxId).area}`}>Alerts</Link>
    </Typography>
  )
}
