import Typography from '@mui/material/Typography'
import { Timestamp } from '../../../lib/Timestamp'

interface QueueWaitNoteProps {
  startedAtUtc: string
  grantedAtUtc: string | null | undefined
}

export function QueueWaitNote({ startedAtUtc, grantedAtUtc }: QueueWaitNoteProps) {
  if (!grantedAtUtc || Date.parse(grantedAtUtc) - Date.parse(startedAtUtc) <= 1000) return null

  return (
    <Typography variant="body2" color="textSecondary">
      Waited in the queue for its place. Running since <Timestamp value={grantedAtUtc} fallback="N/A" />
    </Typography>
  )
}
