import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'
import VerifiedIcon from '@mui/icons-material/Verified'

interface PluginVerifiedBadgeProps {
  docsHref?: string
}

const TOOLTIP_TEXT = 'Verified: the plugin signature was checked against a trusted publisher key configured by the operator or shipped by the Reeve project.'

export function PluginVerifiedBadge({ docsHref }: PluginVerifiedBadgeProps) {
  const tooltipContent = docsHref
    ? (
        <span>
          {TOOLTIP_TEXT}{' '}
          <a href={docsHref} target="_blank" rel="noopener noreferrer">
            How verification works
          </a>
        </span>
      )
    : TOOLTIP_TEXT

  return (
    <Tooltip title={tooltipContent} placement="top">
      <Chip
        icon={<VerifiedIcon />}
        label="Verified"
        color="success"
        size="small"
        tabIndex={0}
        aria-label={`Verified by Reeve. ${TOOLTIP_TEXT}`}
        data-testid="plugin-verified-badge"
      />
    </Tooltip>
  )
}
