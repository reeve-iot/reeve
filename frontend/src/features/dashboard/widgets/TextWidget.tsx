import Typography from '@mui/material/Typography'
import Box from '@mui/material/Box'
import type { TextWidget as TextWidgetType } from '../types'

interface TextWidgetProps {
  widget: TextWidgetType
}

export function TextWidget({ widget }: TextWidgetProps) {
  const variant = {
    small: 'body2' as const,
    medium: 'body1' as const,
    large: 'h6' as const,
  }[widget.fontSize]

  const style = {
    normal: {},
    bold: { fontWeight: 'bold' },
    italic: { fontStyle: 'italic' },
  }[widget.fontStyle]

  return (
    <Box sx={{ p: 1, whiteSpace: 'pre-wrap' }}>
      <Typography variant={variant} sx={style}>
        {widget.content}
      </Typography>
    </Box>
  )
}
