import type { ReactNode } from 'react'
import Box from '@mui/material/Box'
import Divider from '@mui/material/Divider'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'

export interface GlanceRow {
  label: string
  value: ReactNode
  hint?: string
}

export function DeviceGlanceCard({ rows, children }: { rows: readonly GlanceRow[]; children?: ReactNode }) {
  return (
    <Paper elevation={1} component="section" aria-labelledby="device-glance-heading" sx={{ p: 3 }}>
      <Typography id="device-glance-heading" variant="h6" component="h2" sx={{ fontWeight: 600, mb: 1 }}>
        At a glance
      </Typography>
      <Stack divider={<Divider />}>
        {rows.map((row) => (
          <Box key={row.label} sx={{ display: 'flex', justifyContent: 'space-between', gap: 2, py: 1 }}>
            <Tooltip title={row.hint ?? ''} disableHoverListener={!row.hint}>
              <Typography variant="body2" color="textSecondary">{row.label}</Typography>
            </Tooltip>
            <Typography variant="body2" component="div" sx={{ fontWeight: 600, textAlign: 'right', overflowWrap: 'anywhere' }}>
              {row.value}
            </Typography>
          </Box>
        ))}
      </Stack>
      {children}
    </Paper>
  )
}
