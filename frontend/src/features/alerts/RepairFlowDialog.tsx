import { useEffect, useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { useMutation } from '@tanstack/react-query'
import type { ConfigFlowStep } from '../../contracts/generated/configFlow'
import type { RepairFlowSubmitRequest } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { FormStepRenderer } from '../admin/configflow/FormStepRenderer'
import { InfoStepRenderer } from '../admin/configflow/InfoStepRenderer'
import { PollingStepRenderer } from '../admin/configflow/PollingStepRenderer'

interface RepairFlowDialogProps {
  open: boolean
  issueId: string
  issueMessage: string
  onClose: () => void
  onComplete: () => void
}

type FlowState =
  | { phase: 'idle' }
  | { phase: 'starting' }
  | { phase: 'step'; flowId: string; currentStep: ConfigFlowStep; pollIntervalMs?: number | null }
  | { phase: 'done' }
  | { phase: 'error'; message: string }

export function RepairFlowDialog({ open, issueId, issueMessage, onClose, onComplete }: RepairFlowDialogProps) {
  const [state, setState] = useState<FlowState>({ phase: 'idle' })

  const startMutation = useMutation({
    mutationFn: () => apiClient.repairs.startRepairFlow(issueId),
  })

  const submitMutation = useMutation({
    mutationFn: ({ flowId, payload }: { flowId: string; payload: RepairFlowSubmitRequest }) =>
      apiClient.repairs.submitRepairFlow(issueId, flowId, payload),
  })

  const abortMutation = useMutation({
    mutationFn: (flowId: string) => apiClient.repairs.abortRepairFlow(issueId, flowId),
  })

  useEffect(() => {
    if (!open) {
      return
    }
    startMutation.mutate(undefined, {
      onSuccess: (response) => {
        setState({ phase: 'step', flowId: response.flowId, currentStep: response.step })
      },
      onError: (error) => {
        setState({ phase: 'error', message: error.message })
      },
    })
    return () => {
      setState({ phase: 'idle' })
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open])

  function handleSubmit(answers: Record<string, unknown>) {
    if (state.phase !== 'step') return
    const { flowId, currentStep } = state
    submitMutation.mutate(
      { flowId, payload: { stepId: currentStep.id, answers } },
      {
        onSuccess: (response) => {
          if (response.error) {
            setState({ phase: 'error', message: response.message ?? 'An error occurred.' })
          } else if (response.done) {
            setState({ phase: 'done' })
            onComplete()
          } else if (response.retry) {
            setState({ ...state })
          } else if (response.poll) {
            setState({ phase: 'step', flowId, currentStep, pollIntervalMs: response.pollIntervalMs })
          } else if (response.step) {
            setState({ phase: 'step', flowId, currentStep: response.step, pollIntervalMs: null })
          }
        },
        onError: (error) => {
          setState({ phase: 'error', message: error.message })
        },
      },
    )
  }

  function handleClose() {
    if (state.phase === 'step') {
      abortMutation.mutate(state.flowId)
    }
    setState({ phase: 'idle' })
    onClose()
  }

  const retryMessage =
    submitMutation.data?.retry ? (submitMutation.data.message ?? 'Please correct the errors and try again.') : null
  const isSubmitting = submitMutation.isPending

  function renderStep(step: ConfigFlowStep, pollIntervalMs?: number | null) {
    switch (step.mode) {
      case 'Form':
        return (
          <FormStepRenderer
            key={step.id}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onCancel={handleClose}
          />
        )
      case 'InfoMessage':
        return (
          <InfoStepRenderer
            key={step.id}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onCancel={handleClose}
          />
        )
      case 'Polling':
        return (
          <PollingStepRenderer
            key={step.id}
            step={step}
            serverIntervalMs={pollIntervalMs}
            isPending={isSubmitting}
            onPoll={handleSubmit}
            onCancel={handleClose}
          />
        )
      default:
        return <Alert severity="error">This repair flow uses an unsupported step type: {step.mode}.</Alert>
    }
  }

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="sm" fullWidth>
      <DialogTitle>
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          Run repair
        </Typography>
        <Typography variant="body2" color="textSecondary">
          {issueMessage}
        </Typography>
      </DialogTitle>
      <DialogContent>
        <Stack spacing={2}>
          {(state.phase === 'idle' || state.phase === 'starting') && (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
              <CircularProgress />
            </Box>
          )}
          {state.phase === 'step' && (
            <>
              {retryMessage ? <Alert severity="warning">{retryMessage}</Alert> : null}
              {renderStep(state.currentStep, state.pollIntervalMs)}
            </>
          )}
          {state.phase === 'done' && (
            <Stack spacing={2}>
              <Alert severity="success">Repair completed.</Alert>
              <Button variant="contained" onClick={handleClose}>Close</Button>
            </Stack>
          )}
          {state.phase === 'error' && (
            <Stack spacing={2}>
              <Alert severity="error">{state.message}</Alert>
              <Button variant="outlined" onClick={handleClose}>Close</Button>
            </Stack>
          )}
        </Stack>
      </DialogContent>
    </Dialog>
  )
}
