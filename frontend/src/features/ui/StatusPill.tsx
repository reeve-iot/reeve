import Chip from '@mui/material/Chip'
import type { ReactNode } from 'react'
import { toneToChipColor, type StatusTone } from './statusTone'

interface StatusPillProps {
  tone: StatusTone
  children: ReactNode
}

export function StatusPill({ tone, children }: StatusPillProps) {
  return (
    <Chip
      label={children}
      size="small"
      color={toneToChipColor(tone)}
      variant="filled"
    />
  )
}
