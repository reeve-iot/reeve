import { useEffect, useRef } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'

interface ValidateStepRendererProps {
  step: ConfigFlowStep
  isPending: boolean
  onSubmit: (answers: Record<string, unknown>) => void
  onBack?: () => void
  onCancel: () => void
}

export function ValidateStepRenderer({
  step,
  isPending,
  onSubmit,
  onBack,
  onCancel,
}: ValidateStepRendererProps) {
  const onSubmitRef = useRef(onSubmit)
  useEffect(() => {
    onSubmitRef.current = onSubmit
  }, [onSubmit])

  useEffect(() => {
    onSubmitRef.current({})
  }, [])

  return (
    <Stack spacing={2}>
      {step.description ? (
        <Typography variant="body2">{step.description}</Typography>
      ) : null}

      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
        <CircularProgress size={20} />
        <Typography variant="body2" color="textSecondary">
          {isPending ? 'Validating...' : 'Preparing...'}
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
