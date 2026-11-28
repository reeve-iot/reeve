import { Stack } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import { AlertRow } from './AlertRow'

export function DeviceAlertRows({ alerts }: { alerts: readonly Alert[] }) {
  return (
    <Stack component="section" aria-label="Device alerts" spacing={1}>
      {alerts.map((alert) => <AlertRow key={alert.id} alert={alert} />)}
    </Stack>
  )
}
