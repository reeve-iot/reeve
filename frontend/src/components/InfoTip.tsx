import type { ComponentProps, ReactNode } from 'react'
import IconButton from '@mui/material/IconButton'
import Tooltip from '@mui/material/Tooltip'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'

interface InfoTipProps extends Omit<ComponentProps<typeof IconButton>, 'title' | 'children' | 'aria-label'> {
  title: ReactNode
  label: string
  icon?: ReactNode
}

export function InfoTip({ title, label, icon, sx, ...buttonProps }: InfoTipProps) {
  return (
    <Tooltip title={title} describeChild arrow enterTouchDelay={0} leaveTouchDelay={6000}>
      <IconButton size="small" aria-label={label} sx={{ opacity: 0.6, ...sx }} {...buttonProps}>
        {icon ?? <InfoOutlinedIcon fontSize="small" />}
      </IconButton>
    </Tooltip>
  )
}
