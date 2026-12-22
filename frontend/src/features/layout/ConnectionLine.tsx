import { useEffect, useState } from 'react'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import { formatTimestamp } from '../../lib/formatDate'
import { useRealtimeConnectionStore } from '../devices/realtimeConnectionStore'

const SHOWN_AFTER_MS = 5_000

export function ConnectionLine() {
  const connected = useRealtimeConnectionStore((state) => state.connected)
  const upToDateUntil = useRealtimeConnectionStore((state) => state.upToDateUntil)
  const [overdue, setOverdue] = useState<number | null>(null)

  useEffect(() => {
    if (connected || upToDateUntil === null) return undefined
    const timer = setTimeout(() => setOverdue(upToDateUntil), SHOWN_AFTER_MS)
    return () => clearTimeout(timer)
  }, [connected, upToDateUntil])

  if (upToDateUntil === null || overdue !== upToDateUntil) return null

  return (
    <Box
      role="status"
      sx={{
        position: 'sticky',
        top: {
          xs: 'calc(var(--reeve-banner-height, 0px) + 56px)',
          sm: 'calc(var(--reeve-banner-height, 0px) + 64px)',
          lg: 'var(--reeve-banner-height, 0px)',
        },
        zIndex: (theme) => theme.zIndex.appBar - 1,
        px: 2,
        py: 0.5,
        textAlign: 'center',
        bgcolor: 'background.paper',
        borderBottom: '1px solid',
        borderColor: 'divider',
      }}
    >
      <Typography variant="body2" color="textPrimary">
        Not connected. Showing the state from {formatTimestamp(upToDateUntil, { variant: 'time' })}.
      </Typography>
    </Box>
  )
}
