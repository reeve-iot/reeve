import { useEffect, useRef, useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'

interface PollingStepRendererProps {
  step: ConfigFlowStep
  serverIntervalMs?: number | null
  isPending: boolean
  onPoll: (answers: Record<string, unknown>) => void
  onBack?: () => void
  onCancel: () => void
}

export function PollingStepRenderer({
  step,
  serverIntervalMs,
  isPending,
  onPoll,
  onBack,
  onCancel,
}: PollingStepRendererProps) {
  const intervalMs = serverIntervalMs ?? step.pollIntervalMs ?? 2000

  const onPollRef = useRef(onPoll)
  const isPendingRef = useRef(isPending)

  useEffect(() => {
    onPollRef.current = onPoll
  }, [onPoll])

  useEffect(() => {
    isPendingRef.current = isPending
  }, [isPending])

  const [pollNonce, setPollNonce] = useState(0)

  useEffect(() => {
    const timer = setTimeout(() => {
      if (!isPendingRef.current) {
        onPollRef.current({})
      }
      setPollNonce((n) => n + 1)
    }, intervalMs)
    return () => clearTimeout(timer)
  }, [intervalMs, pollNonce])

  return (
    <Stack spacing={2}>
      {step.description ? (
        <Typography variant="body2">{step.description}</Typography>
      ) : null}

      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
        <CircularProgress size={20} />
        <Typography variant="body2" color="textSecondary">
          {isPending ? 'Checking...' : 'Waiting for confirmation...'}
        </Typography>
      </Box>

      <Stack direction="row" spacing={1}>
        {onBack ? (
          <Button variant="outlined" onClick={onBack} disabled={isPending}>
            Back
          </Button>
        ) : null}
        <Button variant="outlined" onClick={onCancel} disabled={isPending}>
          Cancel
        </Button>
      </Stack>
    </Stack>
  )
}
