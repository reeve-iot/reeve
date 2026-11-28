import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Alert as MuiAlert, Button, Stack, Typography } from '@mui/material'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { describeDisabledState } from './disabledReason'

const BLOCKED_CODE = 'automation.blocked.device-model'

export function DisabledAutomationNotice({ automationId, reason, detail = null, modelBlocked = false, repairable }: { automationId: string; reason: string | null; detail?: string | null; modelBlocked?: boolean; repairable: boolean }) {
  const queryClient = useQueryClient()
  const refresh = () => Promise.all([
    queryClient.invalidateQueries({ queryKey: queryKeys.automations }),
    queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }),
  ])
  const enable = useMutation({
    mutationFn: () => apiClient.automations.setEnabled(automationId, { isEnabled: true }),
    onError: () => undefined,
    onSettled: refresh,
  })
  const blocked = enable.error instanceof ApiError && enable.error.status === 409 && enable.error.errorCode === BLOCKED_CODE
  return (
    <Stack spacing={1}>
      <Typography role="status">{`${describeDisabledState(reason, modelBlocked) ?? 'This automation is disabled'}.`}</Typography>
      {detail !== null && detail.trim() !== '' && <Typography variant="body2" color="textSecondary" data-testid="disabled-automation-cause">{detail}</Typography>}
      {blocked && <MuiAlert severity="warning">This automation is blocked by device model findings.</MuiAlert>}
      {enable.isError && !blocked && <MuiAlert severity="error">{enable.error instanceof Error ? enable.error.message : 'Enabling the automation failed.'}</MuiAlert>}
      {repairable && <Button variant="outlined" size="small" disabled={enable.isPending} onClick={() => enable.mutate()}>Enable</Button>}
    </Stack>
  )
}
