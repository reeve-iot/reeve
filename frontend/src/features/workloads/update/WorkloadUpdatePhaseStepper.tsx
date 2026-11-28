import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import CheckCircleIcon from '@mui/icons-material/CheckCircle'
import RadioButtonUncheckedIcon from '@mui/icons-material/RadioButtonUnchecked'
import RadioButtonCheckedIcon from '@mui/icons-material/RadioButtonChecked'
import { getHealthTone } from '../../ui/statusTone'
import { StatusPill } from '../../ui/StatusPill'
import type { WorkloadUpdateIntentResponse } from '../../../contracts/generated/workloads'

const HAPPY_PATH = ['StagingParams', 'ApplyingSidecar', 'HealthGate', 'SwappingModule', 'Completed'] as const

export interface WorkloadUpdatePhaseStepperProps {
  intent: Omit<WorkloadUpdateIntentResponse, 'walkFault' | 'walkFaultSinceUtc'>
}

export function WorkloadUpdatePhaseStepper({ intent }: WorkloadUpdatePhaseStepperProps) {
  const currentIndex = HAPPY_PATH.indexOf(intent.phase as (typeof HAPPY_PATH)[number])
  const isRollback = currentIndex === -1
  const reachedThrough = isRollback ? 0 : currentIndex

  return (
    <Stack spacing={2} data-testid="update-phase-stepper">
      <Stack spacing={1}>
        {HAPPY_PATH.map((phase, index) => {
          const done = index < reachedThrough || (intent.isTerminal && !isRollback)
          const active = !intent.isTerminal && index === currentIndex
          return (
            <Stack
              key={phase}
              direction="row"
              spacing={1}
              data-testid={`phase-${phase}`}
              data-active={active ? 'true' : 'false'}
              data-done={done ? 'true' : 'false'}
              sx={{ alignItems: 'center', opacity: done || active ? 1 : 0.5 }}
            >
              {done ? (
                <CheckCircleIcon fontSize="small" color="success" aria-hidden />
              ) : active ? (
                <RadioButtonCheckedIcon fontSize="small" color="primary" aria-hidden />
              ) : (
                <RadioButtonUncheckedIcon fontSize="small" aria-hidden sx={{ color: 'text.disabled' }} />
              )}
              <Typography
                variant="body2"
                sx={{ fontWeight: active ? 600 : 400, color: active ? 'primary.main' : 'text.primary' }}
              >
                {phase}
              </Typography>
            </Stack>
          )
        })}
      </Stack>

      {intent.steps.length > 0 && (
        <Box>
          <Typography variant="subtitle2" gutterBottom>
            Per-deployment steps
          </Typography>
          <Stack spacing={0.75}>
            {intent.steps.map((step) => {
              const tone = getHealthTone(step.state)
              return (
                <Stack
                  key={`${step.workloadId}-${step.step}`}
                  direction="row"
                  spacing={1}
                  data-testid={`update-step-${step.workloadId}`}
                  sx={{ alignItems: 'center', flexWrap: 'wrap' }}
                >
                  <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                    {step.workloadId}
                  </Typography>
                  <Chip size="small" variant="outlined" label={step.step} />
                  <StatusPill tone={tone}>{step.state}</StatusPill>
                  {step.message && (
                    <Typography variant="caption" color="textSecondary">
                      {step.message}
                    </Typography>
                  )}
                </Stack>
              )
            })}
          </Stack>
        </Box>
      )}
    </Stack>
  )
}
