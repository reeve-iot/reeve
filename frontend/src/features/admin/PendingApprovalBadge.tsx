import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'

interface PendingApprovalBadgeProps {
  version: string
  docsHref?: string
}

export function PendingApprovalBadge({ version }: PendingApprovalBadgeProps) {
  const tooltipText = `Update to version ${version} is on hold — requires approval (anomaly detected).`

  return (
    <Tooltip title={tooltipText} placement="top">
      <Chip
        label="Awaiting approval"
        color="warning"
        size="small"
        variant="outlined"
        data-testid="pending-approval-badge"
      />
    </Tooltip>
  )
}
