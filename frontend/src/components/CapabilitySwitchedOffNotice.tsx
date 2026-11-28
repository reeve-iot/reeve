import Typography from '@mui/material/Typography'
import type { SxProps, Theme } from '@mui/material/styles'
import { InfoCallout } from './InfoCallout'

export const CAPABILITY_SWITCHED_OFF_TITLE = 'Switched off by the deployment'
const CAPABILITY_SWITCHED_OFF_BODY = 'The deployment switched this off. The setting is read when the host starts: change it in the deployment configuration and restart.'

export function CapabilitySwitchedOffNotice({ sx }: { sx?: SxProps<Theme> }) {
  return (
    <InfoCallout sx={{ py: 2, ...sx }}>
      <div>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{CAPABILITY_SWITCHED_OFF_TITLE}</Typography>
        <Typography variant="body2" color="textSecondary">{CAPABILITY_SWITCHED_OFF_BODY}</Typography>
      </div>
    </InfoCallout>
  )
}
