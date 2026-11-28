import Button from '@mui/material/Button'
import Box from '@mui/material/Box'
import OpenInNewIcon from '@mui/icons-material/OpenInNew'
import { Link } from 'react-router-dom'
import type { LinkWidget as LinkWidgetType } from '../types'

interface LinkWidgetProps {
  widget: LinkWidgetType
}

const ABSOLUTE_URL_REGEX = /^(?:[a-z][a-z0-9+.-]*:|\/\/)/i

export function LinkWidget({ widget }: LinkWidgetProps) {
  const isAbsolute = ABSOLUTE_URL_REGEX.test(widget.href)

  if (widget.external || isAbsolute) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', p: 2 }}>
        <Button
          variant="outlined"
          component="a"
          href={widget.href}
          target={widget.external ? '_blank' : undefined}
          rel={widget.external ? 'noopener noreferrer' : undefined}
          endIcon={widget.external ? <OpenInNewIcon /> : undefined}
          fullWidth
        >
          {widget.label || 'Visit link'}
        </Button>
      </Box>
    )
  }

  return (
    <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', p: 2 }}>
      <Button
        variant="contained"
        component={Link}
        to={widget.href}
        fullWidth
      >
        {widget.label || 'Go to page'}
      </Button>
    </Box>
  )
}
