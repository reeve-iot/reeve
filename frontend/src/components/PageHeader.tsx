import { useContext, useLayoutEffect } from 'react'
import type { ReactNode } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import HelpIcon from '@mui/icons-material/Help'
import { InfoTip } from './InfoTip'
import { PageHeaderRegistryContext } from './pageHeaderRegistry'

interface PageHeaderProps {
  title: string
  subtitle?: ReactNode
  help?: string
  titleAction?: ReactNode
  leading?: ReactNode
  primaryAction?: ReactNode
}

export function PageHeader({ title, subtitle, help, leading, titleAction, primaryAction }: PageHeaderProps) {
  const register = useContext(PageHeaderRegistryContext)
  useLayoutEffect(() => register(), [register])

  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 2 }}>
      {leading && <Box sx={{ display: 'flex', flexShrink: 0 }}>{leading}</Box>}
      <Box sx={{ flex: '1 1 14rem', minWidth: 0 }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
          <Typography variant="h5" component="h1" sx={{ fontWeight: 700, lineHeight: 1.3 }}>
            {title}
          </Typography>
          {titleAction}
          {help && (
            <InfoTip title={help} label="About this page" icon={<HelpIcon fontSize="small" />} />
          )}
        </Box>
        {subtitle && (
          <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
            {subtitle}
          </Typography>
        )}
      </Box>
      {primaryAction && <Box sx={{ flexShrink: 0, maxWidth: '100%', ml: 'auto' }}>{primaryAction}</Box>}
    </Box>
  )
}
