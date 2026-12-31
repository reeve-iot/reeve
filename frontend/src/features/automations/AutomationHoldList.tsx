import { Stack, Typography } from '@mui/material'
import type { AutomationHoldResponse } from '../../contracts/generated/automations'
import { describeHold, describeRepair } from './automationHolds'

export function AutomationHoldList({ holds, id, withRepair = false }: { holds: AutomationHoldResponse[]; id?: string; withRepair?: boolean }) {
  if (holds.length === 0) return null
  return (
    <Stack component="ul" id={id} spacing={0.5} aria-label="Holds" sx={{ listStyle: 'none', m: 0, p: 0 }}>
      {holds.map((hold) => (
        <Stack component="li" key={hold.reason} sx={{ overflowWrap: 'anywhere' }}>
          <Typography variant="body2">{describeHold(hold.reason)}</Typography>
          {hold.detail !== null && hold.detail.trim() !== '' && (
            <Typography variant="body2" color="textSecondary">{hold.detail}</Typography>
          )}
          {withRepair && <Typography variant="body2" color="textSecondary">{describeRepair(hold.reason)}</Typography>}
        </Stack>
      ))}
    </Stack>
  )
}

export function AutomationHoldNotice({ isSwitchedOn, holds }: { isSwitchedOn: boolean; holds: AutomationHoldResponse[] }) {
  if (holds.length === 0) return null
  return (
    <Stack spacing={1} role="status">
      <AutomationHoldList holds={holds} withRepair />
      <Typography variant="body2">
        {isSwitchedOn
          ? 'It starts by itself once nothing holds it.'
          : 'It is switched off and stays off after the repair.'}
      </Typography>
    </Stack>
  )
}
