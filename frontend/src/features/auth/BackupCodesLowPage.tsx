import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControlLabel from '@mui/material/FormControlLabel'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { copyToClipboard } from '../../lib/clipboard'
import { StepUpDialog } from './StepUpDialog'
import { useAuthStore, useIsCapabilityOn } from './authStore'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'
import { describeGatedFailure } from './stepUpRetry'
import { useReturnedStepUpProof } from './useReturnedStepUpProof'
import { PageHeader } from '../../components/PageHeader'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'

export function BackupCodesLowPage() {
  const navigate = useNavigate()
  const selfServiceOn = useIsCapabilityOn('accountSelfService')
  const acknowledgeLowBackupCodes = useAuthStore((state) => state.acknowledgeLowBackupCodes)
  const [stepUpOpen, setStepUpOpen] = useState(false)
  const [passwordOpen, setPasswordOpen] = useState(false)
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [codes, setCodes] = useState<string[]>([])
  const [acknowledged, setAcknowledged] = useState(false)

  const [stepUpToken, setStepUpToken] = useState<string | null>(null)
  const [returnedProofUsed, setReturnedProofUsed] = useState(false)
  const returnedStepUp = useReturnedStepUpProof('regenerate_backup_codes', returnedProofUsed)

  const [copyOutcome, setCopyOutcome] = useState<'copied' | 'failed' | null>(null)

  function leave() {
    acknowledgeLowBackupCodes()
    void navigate(POST_AUTH_LANDING_PATH, { replace: true })
  }

  const regenerateMutation = useMutation({
    mutationFn: (payload: { password: string; stepUpToken: string }) =>
      apiClient.auth.regenerateBackupCodes({
        currentPassword: payload.password,
        stepUpToken: payload.stepUpToken,
      }),
    onSuccess: (data) => {
      setPasswordOpen(false)
      setPassword('')
      setError(null)
      setStepUpToken(null)
      setCodes(data.backupCodes)
      setAcknowledged(false)
    },
    onError: (error: Error) => {
      const failure = describeGatedFailure(error)
      if (!failure.stepUpSurvived) {
        setStepUpToken(null)
      }
      setPasswordOpen(true)
      setError(failure.message)
    },
  })

  function submitRegeneration() {
    setError(null)
    const availableToken = stepUpToken
      ?? (returnedStepUp.kind === 'proof' && !returnedProofUsed ? returnedStepUp.proof.token : null)
    if (availableToken !== null) {
      setStepUpToken(availableToken)
      setReturnedProofUsed(true)
      regenerateMutation.mutate({ password, stepUpToken: availableToken })
      return
    }
    setStepUpOpen(true)
  }

  return (
    <Box
      sx={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'background.default',
        p: { xs: 3, sm: 6 },
      }}
    >
      <Paper elevation={2} sx={{ width: '100%', maxWidth: 480, p: { xs: 3, sm: 4 }, borderRadius: 2 }}>
        <Stack spacing={2}>
          <PageHeader title="Your backup codes are running low" />
          <Typography variant="body1" color="textSecondary">
            Backup codes are what gets you back in when your authenticator is not available. Run out
            of them and lose that device, and only an administrator can restore access to this
            account. Generating a new set takes a minute and replaces every code you have now.
          </Typography>
          {selfServiceOn ? null : <CapabilitySwitchedOffNotice />}
          {returnedStepUp.kind === 'proof' && !returnedProofUsed && <Alert severity="success">Confirmation is ready. Enter your password and continue to generate the codes.</Alert>}
          {returnedStepUp.kind === 'expired' && <Alert severity="warning">That confirmation expired. Start the action again.</Alert>}
          {returnedStepUp.kind === 'mismatch' && <Alert severity="error">That confirmation did not match this action and was discarded.</Alert>}
          <Stack direction="row" spacing={2} sx={{ pt: 1 }}>
            <Button
              variant="contained"
              disabled={!selfServiceOn}
              title={selfServiceOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
              onClick={() => { setPassword(''); setError(null); setPasswordOpen(true) }}
            >
              Generate new codes
            </Button>
            <Button variant="outlined" onClick={leave}>
              Later
            </Button>
          </Stack>
        </Stack>
      </Paper>

      <Dialog
        open={passwordOpen}
        onClose={() => { setPasswordOpen(false); setPassword(''); setError(null) }}
        maxWidth="sm"
        fullWidth
      >
        <DialogTitle>Generate new backup codes</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography>
              This replaces every backup code you have now. Any list or printout you kept stops
              working the moment the new codes are issued. You will need your password and your
              second factor to confirm.
            </Typography>
            {error && <Alert severity="error">{error}</Alert>}
            <TextField
              label="Current password"
              type="password"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              autoComplete="current-password"
              autoFocus
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setPasswordOpen(false); setPassword(''); setError(null) }}>
            Cancel
          </Button>
          <Button
            variant="contained"
            onClick={submitRegeneration}
            disabled={!password || regenerateMutation.isPending}
          >
            Continue
          </Button>
        </DialogActions>
      </Dialog>

      {stepUpOpen && (
        <StepUpDialog
          open
          purpose="regenerate_backup_codes"
          onConfirmed={(token) => {
            setStepUpOpen(false)
            setStepUpToken(token)
            regenerateMutation.mutate({ password, stepUpToken: token })
          }}
          onCancel={() => setStepUpOpen(false)}
        />
      )}

      <Dialog open={codes.length > 0} maxWidth="sm" fullWidth>
        <DialogTitle>Save your backup codes</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Alert severity="warning">
              These replace every backup code you had before — the old ones no longer work. Save
              them in a safe place; they are shown only once, and each code can only be used once.
            </Alert>
            <Paper variant="outlined" sx={{ p: 2 }}>
              <Stack spacing={0.5}>
                {codes.map((code) => (
                  <Typography key={code} component="code" sx={{ fontFamily: 'monospace' }}>
                    {code}
                  </Typography>
                ))}
              </Stack>
            </Paper>
            <Button
              variant="outlined"
              size="small"
              onClick={() => {
                void copyToClipboard(codes.join('\n')).then((ok) => setCopyOutcome(ok ? 'copied' : 'failed'))
              }}
            >
              Copy all codes
            </Button>
            {copyOutcome === 'copied' && (
              <Alert severity="success">All {codes.length} codes copied to the clipboard.</Alert>
            )}
            {copyOutcome === 'failed' && (
              <Alert severity="warning">
                This browser would not let the page use the clipboard — that is normal on a server
                reached over plain http. Select the codes above and copy them by hand, or write them
                down, before you continue.
              </Alert>
            )}
            <FormControlLabel
              control={<Checkbox checked={acknowledged} onChange={(e) => setAcknowledged(e.target.checked)} />}
              label="I have saved these backup codes in a secure location"
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button
            variant="contained"
            disabled={!acknowledged}
            onClick={leave}
          >
            Done
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
