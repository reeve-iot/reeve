import Typography from '@mui/material/Typography'
import type { SxProps, Theme } from '@mui/material/styles'
import { InfoCallout } from './InfoCallout'

export const MANAGED_FEATURE_TITLE = 'Managed by the deployment configuration'
export const MANAGED_FEATURE_BODY = 'This setting comes from the deployment and cannot be edited here. Change it in the deployment configuration.'

export function ManagedFeatureNotice({ sx }: { sx?: SxProps<Theme> }) {
  return (
    <InfoCallout sx={{ py: 2, ...sx }}>
      <div>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>{MANAGED_FEATURE_TITLE}</Typography>
        <Typography variant="body2" color="textSecondary">{MANAGED_FEATURE_BODY}</Typography>
      </div>
    </InfoCallout>
  )
}
