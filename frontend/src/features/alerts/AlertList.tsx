import { useState, type ReactNode } from 'react'
import { Box, Button, Divider, Paper, Stack } from '@mui/material'
import { useQueryClient } from '@tanstack/react-query'
import type { Alert } from '../../contracts/alertContracts'
import { queryKeys } from '../../lib/queryKeys'
import { AlertRow } from './AlertRow'
import { RepairFlowDialog } from './RepairFlowDialog'

export function AlertList({ alerts, header, footer }: { alerts: readonly Alert[]; header?: ReactNode; footer?: ReactNode }) {
  const queryClient = useQueryClient()
  const [repairing, setRepairing] = useState<Alert | null>(null)
  return (
    <Paper variant="outlined" sx={{ bgcolor: 'background.paper', overflow: 'hidden' }}>
      {header ? <Box sx={{ px: { xs: 2, sm: 2.5 }, py: 1.5 }}>{header}</Box> : null}
      {header ? <Divider /> : null}
      <Stack divider={<Divider flexItem />} component="div">
        {alerts.map((alert) => (
          <Stack key={alert.id} spacing={1} sx={{ px: { xs: 2, sm: 2.5 }, py: 1.75, minWidth: 0 }} data-testid={`alert-item-${alert.id}`}>
            <AlertRow alert={alert} />
            {alert.repairFlowId && alert.canAct ? (
              <Box>
                <Button size="small" variant="contained" onClick={() => setRepairing(alert)} data-testid={`alert-${alert.id}-repair`}>
                  Repair
                </Button>
              </Box>
            ) : null}
          </Stack>
        ))}
      </Stack>
      {footer ? <Divider /> : null}
      {footer ? <Box sx={{ px: { xs: 2, sm: 2.5 }, py: 1.25 }}>{footer}</Box> : null}
      {repairing !== null ? (
        <RepairFlowDialog
          open
          issueId={repairing.id}
          issueMessage={repairing.message}
          onClose={() => setRepairing(null)}
          onComplete={() => { void queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }); void queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }) }}
        />
      ) : null}
    </Paper>
  )
}
