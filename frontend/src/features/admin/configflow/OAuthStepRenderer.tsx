import { useCallback, useEffect, useRef, useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'

const OAUTH_CALLBACK_CHANNEL = 'reeve-oauth'

interface OAuthStepRendererProps {
  flowId: string
  step: ConfigFlowStep
  isPending: boolean
  onSubmit: (answers: Record<string, unknown>) => void
  onBack?: () => void
  onCancel: () => void
}

export function OAuthStepRenderer({ flowId, step, isPending, onSubmit, onBack, onCancel }: OAuthStepRendererProps) {
  const [waiting, setWaiting] = useState(false)
  const [popupError, setPopupError] = useState<string | null>(null)
  const popupRef = useRef<Window | null>(null)
  const messageHandlerRef = useRef<((event: MessageEvent) => void) | null>(null)
  const channelRef = useRef<BroadcastChannel | null>(null)
  const submittedRef = useRef(false)

  function stopListening() {
    if (messageHandlerRef.current) {
      window.removeEventListener('message', messageHandlerRef.current)
      messageHandlerRef.current = null
    }
    if (channelRef.current) {
      channelRef.current.close()
      channelRef.current = null
    }
  }

  const onSubmitRef = useRef(onSubmit)
  useEffect(() => {
    onSubmitRef.current = onSubmit
  }, [onSubmit])

  useEffect(() => {
    if (!isPending) submittedRef.current = false
  }, [isPending])

  const stepId = step.id
  const handleOpen = useCallback(() => {
    const url = step.oAuthAuthorizationUrl
    if (!url) {
      setPopupError('OAuth authorization URL is missing.')
      return
    }
    setPopupError(null)
    setWaiting(true)

    const popup = window.open(url, 'reeve_oauth', 'width=600,height=700,noopener=0')
    if (!popup) {
      setPopupError('Failed to open OAuth popup. Please allow popups for this site.')
      setWaiting(false)
      return
    }
    popupRef.current = popup

    function handleAnnouncement(announcement: unknown) {
      if (!announcement || typeof announcement !== 'object') {
        return
      }
      const data = announcement as Record<string, unknown>
      if (data.flowId !== flowId || data.stepId !== stepId) {
        return
      }
      if (data.type === 'oauth-error') {
        setWaiting(false)
        setPopupError('OAuth authorization failed. Please try again.')
        return
      }
      if (data.type !== 'oauth-complete' || submittedRef.current) {
        return
      }
      submittedRef.current = true
      onSubmitRef.current({})
    }

    function handleMessage(event: MessageEvent) {
      if (event.origin === window.location.origin) {
        handleAnnouncement(event.data)
      }
    }

    stopListening()
    messageHandlerRef.current = handleMessage
    window.addEventListener('message', handleMessage)
    const channel = new BroadcastChannel(OAUTH_CALLBACK_CHANNEL)
    channel.onmessage = (event: MessageEvent) => handleAnnouncement(event.data)
    channelRef.current = channel
  }, [flowId, stepId, step.oAuthAuthorizationUrl])

  function handleRestart() {
    if (popupRef.current && !popupRef.current.closed) {
      popupRef.current.close()
    }
    setWaiting(false)
  }

  useEffect(() => {
    return () => {
      stopListening()
      if (popupRef.current && !popupRef.current.closed) {
        popupRef.current.close()
      }
    }
  }, [])

  return (
    <Stack spacing={2}>
      {step.description ? (
        <Typography variant="body2">{step.description}</Typography>
      ) : null}

      {popupError ? <Alert severity="error">{popupError}</Alert> : null}

      {waiting ? (
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <CircularProgress size={20} />
          <Typography variant="body2" color="textSecondary">
            Waiting for authorization...
          </Typography>
        </Box>
      ) : null}

      <Stack direction="row" spacing={1}>
        {waiting ? (
          <Button variant="contained" onClick={handleRestart} disabled={isPending}>
            Restart authorization
          </Button>
        ) : (
          <Button variant="contained" onClick={handleOpen} disabled={isPending}>
            Authorize
          </Button>
        )}
        {onBack ? (
          <Button variant="outlined" onClick={onBack} disabled={isPending || waiting}>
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
