import type { ReactNode } from 'react'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { CapabilityModelEntry } from './capabilityRendering'

interface CapabilityGroupProps {
  title: string
  entries: (CapabilityModelEntry | undefined)[]
  children: ReactNode
}

export function CapabilityGroup({ title, entries, children }: CapabilityGroupProps) {
  if (entries.every((entry) => entry === undefined)) return null

  return (
    <Box component="section" aria-label={title}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'baseline', mb: 1 }}>
        <Typography variant="overline" color="textSecondary" sx={{ fontSize: '0.65rem', letterSpacing: 1, fontWeight: 700 }}>
          {title}
        </Typography>
      </Stack>
      <Stack spacing={1.5}>{children}</Stack>
    </Box>
  )
}
