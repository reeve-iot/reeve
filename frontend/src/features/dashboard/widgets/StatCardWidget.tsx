import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { StatCardWidget as StatCardWidgetType } from '../types'

interface StatCardWidgetProps {
  widget: StatCardWidgetType
}

export function StatCardWidget({ widget }: StatCardWidgetProps) {
  return (
    <Box
      sx={{
        display: 'flex',
        flexDirection: 'column',
        justifyContent: 'center',
        alignItems: 'center',
        height: '100%',
        minHeight: 100,
        textAlign: 'center',
        p: 2,
      }}
    >
      <Typography variant="caption" color="textSecondary" sx={{ textTransform: 'uppercase', mb: 0.5, fontWeight: 'bold' }}>
        {widget.title}
      </Typography>
      <Typography variant="h3" color="primary" sx={{ fontWeight: 'bold' }}>
        {widget.value}
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
        {widget.subtitle}
      </Typography>
    </Box>
  )
}
