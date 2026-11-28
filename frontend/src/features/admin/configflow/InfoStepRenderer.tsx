import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'

interface InfoStepRendererProps {
  step: ConfigFlowStep
  isPending: boolean
  onSubmit: (answers: Record<string, unknown>) => void
  onBack?: () => void
  onCancel: () => void
}

export function InfoStepRenderer({ step, isPending, onSubmit, onBack, onCancel }: InfoStepRendererProps) {
  return (
    <Stack spacing={2}>
      <Paper
        variant="outlined"
        sx={{ p: 2, borderRadius: 1.5, borderColor: 'info.main', bgcolor: 'info.50' }}
      >
        <Stack direction="row" spacing={1.5} sx={{ alignItems: 'flex-start' }}>
          <InfoOutlinedIcon color="info" sx={{ mt: 0.25 }} />
          <Box>
            {step.description ? (
              <Typography variant="body2">{step.description}</Typography>
            ) : (
              <Typography variant="body2" color="textSecondary">No additional information for this step.</Typography>
            )}
          </Box>
        </Stack>
      </Paper>

      <Stack direction="row" spacing={1}>
        <Button
          variant="contained"
          onClick={() => onSubmit({})}
          disabled={isPending}
        >
          {isPending ? 'Continuing...' : 'Continue'}
        </Button>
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
