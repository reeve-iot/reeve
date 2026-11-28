import { useEffect, useRef, useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import Step from '@mui/material/Step'
import StepLabel from '@mui/material/StepLabel'
import Stepper from '@mui/material/Stepper'
import Typography from '@mui/material/Typography'
import { useMutation } from '@tanstack/react-query'
import { QRCodeSVG } from 'qrcode.react'
import type { ConfigFlowStep } from '../../contracts/generated/configFlow'
import type { PluginConfigFieldResponse, RequestedPermission } from '../../contracts/generated/plugins'
import { USER_FACING_DEVICE_TYPES } from '../../contracts/deviceTypes'
import { ApiError } from '../../lib/http'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useConfigFlow } from './configflow/useConfigFlow'
import { FormStepRenderer } from './configflow/FormStepRenderer'
import { InfoStepRenderer } from './configflow/InfoStepRenderer'
import { OAuthStepRenderer } from './configflow/OAuthStepRenderer'
import { PollingStepRenderer } from './configflow/PollingStepRenderer'
import { ValidateStepRenderer } from './configflow/ValidateStepRenderer'
import { PluginPermissionConsent } from './PluginPermissionConsent'

const CONFIG_FLOW_EXPIRED_ERROR_CODE = 'CONFIG_FLOW_EXPIRED'

interface ConfigFlowDialogProps {
  open: boolean
  pluginTypeId: string
  pluginDisplayName: string
  onClose: () => void
  onComplete: (pluginInstanceId: string) => void
  initialFlow?: { flowId: string; step: ConfigFlowStep } | null
  title?: string
  restartFlow?: () => Promise<{ flowId: string; step: ConfigFlowStep }>
  editingExisting?: boolean
  consent?: {
    requestedPermissions: RequestedPermission[]
    requestedDeviceTypes: string[]
    requestedHosts: string[]
    configFields?: readonly PluginConfigFieldResponse[]
  } | null
  hostTokens?: readonly string[]
}

type FlowState =
  | { phase: 'idle' }
  | { phase: 'starting' }
  | { phase: 'step'; flowId: string; currentStep: ConfigFlowStep; stepHistory: ConfigFlowStep[]; pollIntervalMs?: number | null }
  | { phase: 'done'; pluginInstanceId: string; actionResult?: Record<string, unknown> | null }
  | { phase: 'error'; message: string; flowId?: string }
  | { phase: 'expired' }

function historyFor(
  next: ConfigFlowStep,
  current: ConfigFlowStep,
  history: ConfigFlowStep[],
): ConfigFlowStep[] {
  if (next.id === current.id) return history
  const visited = history.findIndex((step) => step.id === next.id)
  return visited < 0 ? [...history, current] : history.slice(0, visited)
}

function backTargetIndex(history: ConfigFlowStep[]): number {
  for (let i = history.length - 1; i >= 0; i--) {
    const step = history[i]
    if (step.mode !== 'OAuth2') return i
    if (!step.allowBack) return -1
  }
  return -1
}

export function ConfigFlowDialog({
  open,
  pluginTypeId,
  pluginDisplayName,
  onClose,
  onComplete,
  initialFlow,
  title,
  restartFlow,
  consent,
  editingExisting = false,
  hostTokens,
}: ConfigFlowDialogProps) {
  const [flowState, setFlowState] = useState<FlowState>({ phase: 'idle' })
  const { startMutation, submitMutation, abortMutation } = useConfigFlow()
  const startToken = useRef(0)
  const canRestart = !initialFlow || !!restartFlow
  useEffect(
    () => () => {
      startToken.current++
    },
    [],
  )

  const hasConsent =
    !!consent &&
    !initialFlow &&
    (consent.requestedPermissions.length > 0 ||
      consent.requestedDeviceTypes.length > 0 ||
      consent.requestedHosts.length > 0)

  const [grantedCodes, setGrantedCodes] = useState<string[]>(consent?.requestedPermissions.map((p) => p.code) ?? [])
  const [grantedDeviceTypes, setGrantedDeviceTypes] = useState<string[]>(consent?.requestedDeviceTypes ?? [])
  const [grantedHosts, setGrantedHosts] = useState<string[]>(consent?.requestedHosts ?? [])

  const grantMutation = useMutation({
    mutationFn: () =>
      apiClient.pluginPermissions.update(pluginTypeId, {
        grantedCodes,
        grantedDeviceTypes,
        grantedHosts,
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginPermissions(pluginTypeId) })
    },
  })

  function startNewFlow() {
    const token = ++startToken.current
    setFlowState({ phase: 'starting' })
    const request = restartFlow ? restartFlow() : startMutation.mutateAsync(pluginTypeId)
    request.then(
      (response) => {
        if (token !== startToken.current) {
          abortMutation.mutate(response.flowId)
          return
        }
        setFlowState({ phase: 'step', flowId: response.flowId, currentStep: response.step, stepHistory: [] })
      },
      (error: unknown) => {
        if (token !== startToken.current) return
        setFlowState({ phase: 'error', message: error instanceof Error ? error.message : 'Failed to start.' })
      },
    )
  }

  function handleOpen() {
    if (flowState.phase !== 'idle') return
    if (initialFlow) {
      setFlowState({
        phase: 'step',
        flowId: initialFlow.flowId,
        currentStep: initialFlow.step,
        stepHistory: [],
      })
      return
    }
    startNewFlow()
  }

  function handleClose() {
    const liveFlowId = flowState.phase === 'step' || flowState.phase === 'error' ? flowState.flowId : undefined
    if (liveFlowId) abortMutation.mutate(liveFlowId)
    startToken.current++
    setFlowState({ phase: 'idle' })
    onClose()
  }

  function handleSubmit(answers: Record<string, unknown>) {
    if (flowState.phase !== 'step') return
    const { flowId, currentStep, stepHistory } = flowState
    submitMutation.mutate(
      { flowId, payload: { stepId: currentStep.id, answers } },
      {
        onSuccess: (response) => {
          if (response.error) {
            setFlowState({ phase: 'error', message: response.message ?? 'An error occurred.' })
          } else if (response.done && response.pluginInstanceId) {
            setFlowState({
              phase: 'done',
              pluginInstanceId: response.pluginInstanceId,
              actionResult: response.actionResult ?? null,
            })
            onComplete(response.pluginInstanceId)
          } else if (response.retry) {
            setFlowState({ ...flowState })
          } else if (response.poll) {
            setFlowState({
              phase: 'step',
              flowId,
              currentStep,
              stepHistory,
              pollIntervalMs: response.pollIntervalMs,
            })
          } else if (response.step) {
            setFlowState({
              phase: 'step',
              flowId,
              currentStep: response.step,
              stepHistory: historyFor(response.step, currentStep, stepHistory),
              pollIntervalMs: null,
            })
          }
        },
        onError: (error) => {
          if (error instanceof ApiError && error.errorCode === CONFIG_FLOW_EXPIRED_ERROR_CODE) {
            setFlowState({ phase: 'expired' })
          } else {
            setFlowState({ phase: 'error', message: error.message, flowId })
          }
        },
      },
    )
  }

  function handleBack() {
    if (flowState.phase !== 'step') return
    const { stepHistory } = flowState
    const target = backTargetIndex(stepHistory)
    if (target < 0) return
    setFlowState({
      ...flowState,
      currentStep: stepHistory[target],
      stepHistory: stepHistory.slice(0, target),
    })
  }

  function handleRestart() {
    if (flowState.phase === 'error' && flowState.flowId) abortMutation.mutate(flowState.flowId)
    startNewFlow()
  }

  function handleDialogOpen() {
    if (flowState.phase === 'idle') {
      handleOpen()
    }
  }

  const retryMessage = submitMutation.data?.retry ? (submitMutation.data.message ?? 'Please correct the errors and try again.') : null
  const isSubmitting = submitMutation.isPending

  function renderStep(step: ConfigFlowStep, flowId: string, stepHistory: ConfigFlowStep[], pollIntervalMs?: number | null) {
    const canBack = step.allowBack && backTargetIndex(stepHistory) >= 0
    const backHandler = canBack ? handleBack : undefined

    switch (step.mode) {
      case 'Form':
        return (
          <FormStepRenderer
            key={step.id}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onBack={backHandler}
            onCancel={handleClose}
            editingExisting={editingExisting}
            hostTokens={hostTokens}
          />
        )
      case 'InfoMessage':
        return (
          <InfoStepRenderer
            key={step.id}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onBack={backHandler}
            onCancel={handleClose}
          />
        )
      case 'OAuth2':
        return (
          <OAuthStepRenderer
            key={step.id}
            flowId={flowId}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onBack={backHandler}
            onCancel={handleClose}
          />
        )
      case 'Polling':
        return (
          <PollingStepRenderer
            key={`${step.id}-${flowId}`}
            step={step}
            serverIntervalMs={pollIntervalMs}
            isPending={isSubmitting}
            onPoll={handleSubmit}
            onBack={backHandler}
            onCancel={handleClose}
          />
        )
      case 'Validate':
        return (
          <ValidateStepRenderer
            key={step.id}
            step={step}
            isPending={isSubmitting}
            onSubmit={handleSubmit}
            onBack={backHandler}
            onCancel={handleClose}
          />
        )
      case 'ClientValue':
        return (
          <Stack spacing={2}>
            <Alert severity="info">This step needs the Reeve app. Start this action from the app.</Alert>
            <Button variant="outlined" onClick={handleClose}>Cancel</Button>
          </Stack>
        )
      default:
        return (
          <Stack spacing={2}>
            <Alert severity="error">Unknown step mode: {step.mode}</Alert>
            <Button variant="outlined" onClick={handleClose}>Cancel</Button>
          </Stack>
        )
    }
  }

  const stepHistoryForStepper =
    flowState.phase === 'step' ? flowState.stepHistory : []
  const activeStepIndex = stepHistoryForStepper.length

  return (
    <Dialog
      open={open}
      onClose={handleClose}
      slotProps={{ transition: { onEntered: handleDialogOpen } }}
      maxWidth="sm"
      fullWidth
    >
      <DialogTitle>
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          {title ?? `${pluginDisplayName} — Setup`}
        </Typography>
        {flowState.phase === 'step' && flowState.currentStep.title ? (
          <Typography variant="body2" color="textSecondary">
            {flowState.currentStep.title}
          </Typography>
        ) : null}
      </DialogTitle>

      {flowState.phase === 'step' && flowState.stepHistory.length > 0 ? (
        <Box sx={{ px: 3, pb: 1, overflowX: 'auto' }}>
          <Stepper activeStep={activeStepIndex} alternativeLabel>
            {flowState.stepHistory.map((s, i) => (
              <Step key={s.id} completed={i < activeStepIndex}>
                <StepLabel>{s.title}</StepLabel>
              </Step>
            ))}
            <Step key={flowState.currentStep.id} active>
              <StepLabel>{flowState.currentStep.title}</StepLabel>
            </Step>
          </Stepper>
          <Divider sx={{ mt: 1.5 }} />
        </Box>
      ) : null}

      <DialogContent>
        <Stack spacing={2}>
          {flowState.phase === 'idle' || flowState.phase === 'starting' ? (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 3 }}>
              <CircularProgress />
            </Box>
          ) : null}

          {flowState.phase === 'step' ? (
            <>
              {retryMessage ? (
                <Alert severity="warning">{retryMessage}</Alert>
              ) : null}
              {renderStep(flowState.currentStep, flowState.flowId, flowState.stepHistory, flowState.pollIntervalMs)}
            </>
          ) : null}

          {flowState.phase === 'done' ? (
            hasConsent && !grantMutation.isSuccess ? (
              <Stack spacing={2}>
                <Alert severity="success">Plugin instance created. Review what it can access:</Alert>
                <PluginPermissionConsent
                  requestedPermissions={consent!.requestedPermissions}
                  requestedDeviceTypes={consent!.requestedDeviceTypes}
                  requestedHosts={consent!.requestedHosts}
                  checkedCodes={grantedCodes}
                  checkedDeviceTypes={grantedDeviceTypes}
                  checkedHosts={grantedHosts}
                  onChangeCodes={setGrantedCodes}
                  onChangeDeviceTypes={setGrantedDeviceTypes}
                  onChangeHosts={setGrantedHosts}
                  lockRequired
                  allowDeviceTypeRestriction
                  restrictableDeviceTypes={[...USER_FACING_DEVICE_TYPES]}
                  disabled={grantMutation.isPending}
                  configFields={consent!.configFields}
                />
                {grantMutation.error ? <Alert severity="error">{(grantMutation.error as Error).message}</Alert> : null}
                <Button
                  variant="contained"
                  disabled={grantMutation.isPending}
                  onClick={() => grantMutation.mutate()}
                >
                  {grantMutation.isPending ? 'Saving…' : 'Grant & finish'}
                </Button>
              </Stack>
            ) : flowState.actionResult && Object.keys(flowState.actionResult).length > 0 ? (
              <ActionResultPanel result={flowState.actionResult} onClose={handleClose} />
            ) : (
              <Stack spacing={2}>
                <Alert severity="success">Plugin instance created successfully.</Alert>
                <Button variant="contained" onClick={handleClose}>Close</Button>
              </Stack>
            )
          ) : null}

          {flowState.phase === 'error' ? (
            <Stack spacing={2}>
              <Alert severity="error">{flowState.message}</Alert>
              <Stack direction="row" spacing={1}>
                {canRestart ? <Button variant="contained" onClick={handleRestart}>Try again</Button> : null}
                <Button variant="outlined" onClick={handleClose}>Cancel</Button>
              </Stack>
            </Stack>
          ) : null}

          {flowState.phase === 'expired' ? (
            <Stack spacing={2}>
              <Alert severity="warning">
                {canRestart
                  ? 'Your setup session has expired. Please start over.'
                  : 'Your setup session has expired. Close this dialog and begin again.'}
              </Alert>
              <Stack direction="row" spacing={1}>
                {canRestart ? <Button variant="contained" onClick={handleRestart}>Start over</Button> : null}
                <Button variant="outlined" onClick={handleClose}>Cancel</Button>
              </Stack>
            </Stack>
          ) : null}
        </Stack>
      </DialogContent>
    </Dialog>
  )
}

const ACTION_RESULT_QR_KEY = 'QrCode'
const ACTION_RESULT_QR_MAX_LENGTH = 512

function isQrEncodable(value: string): boolean {
  if (value.trim().length === 0 || value.length > ACTION_RESULT_QR_MAX_LENGTH) return false
  try {
    encodeURI(value)
    return true
  } catch {
    return false
  }
}

function ActionResultPanel({
  result,
  onClose,
}: {
  result: Record<string, unknown>
  onClose: () => void
}) {
  const description = typeof result.Description === 'string' ? result.Description : null
  const rest = Object.entries(result).filter(
    ([key, value]) =>
      key !== 'Description' && key !== 'Success' && value !== null && value !== undefined && value !== '',
  )
  const qrCode = result[ACTION_RESULT_QR_KEY]
  const scannable = typeof qrCode === 'string' && isQrEncodable(qrCode) ? qrCode : null

  return (
    <Stack spacing={2}>
      <Alert severity="success">The action completed.</Alert>
      {scannable ? (
        <Box sx={{ display: 'flex', justifyContent: 'center' }}>
          <QRCodeSVG value={scannable} size={216} level="M" marginSize={4} role="img" aria-label="QR code" />
        </Box>
      ) : null}
      {description ? (
        <Box
          component="pre"
          sx={{
            m: 0,
            p: 1.5,
            borderRadius: 1,
            bgcolor: 'action.hover',
            fontFamily: 'monospace',
            fontSize: '0.875rem',
            whiteSpace: 'pre-wrap',
            wordBreak: 'break-word',
          }}
        >
          {description}
        </Box>
      ) : null}
      {rest.length > 0 ? (
        <Stack spacing={0.5}>
          {rest.map(([key, value]) => (
            <Typography key={key} variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
              <strong>{key}:</strong> {String(value)}
            </Typography>
          ))}
        </Stack>
      ) : null}
      {typeof qrCode === 'string' && qrCode.length > 0 ? (
        <Alert severity="warning">
          Copy anything you need now — this is shown once and is not stored anywhere.
        </Alert>
      ) : null}
      <Button variant="contained" onClick={onClose}>Close</Button>
    </Stack>
  )
}
