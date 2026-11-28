import { useId } from 'react'
import { Alert as MuiAlert, Paper, Stack, Typography } from '@mui/material'
import { useAuthStore } from '../auth/authStore'
import { DeviceAlertRows } from './DeviceAlertRows'
import { FindingGroups } from './FindingList'
import { useSubjectAlerts } from './useAlerts'
import { useCanViewModelFindings, useModelFindings } from './useModelFindings'

export function DeviceFindingsBox({ deviceId }: { deviceId: string }) {
  const headingId = useId()
  const canViewFindings = useCanViewModelFindings()
  const canManage = useAuthStore((state) => state.user?.permissions.includes('devices.manage') ?? false)
  const findings = useModelFindings({ deviceId })
  const alerts = useSubjectAlerts('Device', deviceId, { enabled: canManage })
  const alertItems = canManage ? alerts.data?.items ?? [] : []
  const failed = canViewFindings && findings.isError
  const findingItems = canViewFindings && !failed ? findings.data ?? [] : []
  if (!failed && findingItems.length === 0 && alertItems.length === 0) return null
  return (
    <Paper component="section" aria-labelledby={headingId} elevation={1} sx={{ p: 3 }}>
      <Stack spacing={1}>
        <Typography id={headingId} variant="h6" component="h2">Model findings</Typography>
        {alertItems.length > 0 ? <DeviceAlertRows alerts={alertItems} /> : null}
        {failed ? <MuiAlert severity="error">Findings could not be loaded.</MuiAlert> : null}
        <FindingGroups findings={findingItems} headingLevel={3} open={{ objectType: 'device', objectId: deviceId }} />
      </Stack>
    </Paper>
  )
}
