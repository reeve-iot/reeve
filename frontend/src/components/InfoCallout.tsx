import Box from '@mui/material/Box'
import type { SxProps, Theme } from '@mui/material/styles'
import type { ReactNode } from 'react'

type Tone = 'info' | 'success' | 'warning' | 'neutral'
const TONE = {
  info:    { bg: 'info.50',    border: 'info.200' },
  success: { bg: 'success.50', border: 'success.200' },
  warning: { bg: 'warning.50', border: 'warning.200' },
  neutral: { bg: 'surface.inset',    border: 'divider' },
} as const

export function InfoCallout({ tone = 'info', children, sx }: { tone?: Tone; children: ReactNode; sx?: SxProps<Theme> }) {
  const t = TONE[tone]
  return (
    <Box sx={{ bgcolor: t.bg, border: '1px solid', borderColor: t.border, borderRadius: 2, p: 3, ...sx }}>
      {children}
    </Box>
  )
}
