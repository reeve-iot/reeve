import { useEffect, useRef, useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import Link from '@mui/material/Link'
import Paper from '@mui/material/Paper'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { startAuthentication } from '@simplewebauthn/browser'
import type { LoginResponse } from '../../contracts/generated/identity'
import { apiClient } from '../../lib/api'
import { clearBindingVerifier, readBindingVerifier } from './challengeBinding'
import { useAuthStore } from './authStore'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'

type TwoFaMode = 'totp' | 'backup' | 'webauthn'

interface TwoFactorChallengeProps {
  challengeToken: string
  availableMethods: string[]
  onCancel: () => void
}

function resolveMethods(availableMethods: string[]): string[] {
  return availableMethods.length > 0 ? availableMethods : ['totp']
}

function soleMethodMode(methods: string[]): TwoFaMode {
  if (methods.length !== 1) {
    return 'totp'
  }
  if (methods[0] === 'backup_code') {
    return 'backup'
  }
  if (methods[0] === 'webauthn') {
    return 'webauthn'
  }
  return 'totp'
}

function classifyFailure(error: Error, fallbackMessage: string): { message: string; spent: boolean } {
  const message = error.message.toLowerCase()
  if (error.name === 'NotAllowedError') {
    return { message: 'Security key sign-in was cancelled or timed out.', spent: false }
  }
  if (message.includes('expired')) {
    return { message: 'The 2FA challenge has expired. Please log in again.', spent: true }
  }
  if (message.includes('totp_locked')) {
    return {
      message: 'Too many wrong authenticator codes for this account. Try again later, or use a backup code or a security key.',
      spent: false,
    }
  }
  if (message.includes('rate_limited')) {
    return { message: 'Too many failed attempts. Please log in again.', spent: true }
  }
  if (message.includes('unknown_or_used')) {
    return { message: 'Invalid or already-used backup code.', spent: false }
  }
  if (message.includes('unknown_credential')) {
    return { message: 'Security key not recognised. Choose a different method or contact your admin.', spent: false }
  }
  return { message: fallbackMessage, spent: false }
}

function twoFaTitle(mode: TwoFaMode): string {
  if (mode === 'totp') return 'Enter the 6-digit code from your authenticator app.'
  if (mode === 'webauthn') return 'Use your security key to sign in.'
  return 'Enter a backup code.'
}

function isVerifyDisabled(mode: TwoFaMode, pending: boolean, spent: boolean, totpCode: string, backupCode: string): boolean {
  return (
    pending ||
    spent ||
    (mode === 'totp' && totpCode.length !== 6) ||
    (mode === 'backup' && backupCode.length === 0)
  )
}

function modeOfMethodValue(value: string): TwoFaMode {
  return value === 'backup_code' ? 'backup' : (value as TwoFaMode)
}

function renderMethodChooser({ methods, twoFaMode, onModeChange, onContinue, onCancel }: {
  methods: string[]
  twoFaMode: TwoFaMode
  onModeChange: (mode: TwoFaMode) => void
  onContinue: () => void
  onCancel: () => void
}) {
  return (
    <Box
      sx={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'background.default',
      }}
    >
      <Paper
        elevation={2}
        sx={{ width: '100%', maxWidth: 440, p: { xs: 3, sm: 4 }, borderRadius: 2 }}
      >
        <Stack spacing={0.5} sx={{ mb: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 700, letterSpacing: 1.5 }}>
            Two-factor authentication
          </Typography>
          <Typography variant="h5" color="textPrimary" sx={{ fontWeight: 700 }}>
            Choose how to verify your identity
          </Typography>
        </Stack>
        <FormControl component="fieldset" fullWidth>
          <RadioGroup
            aria-label="2FA method"
            value={twoFaMode === 'backup' ? 'backup_code' : twoFaMode}
            onChange={(e) => onModeChange(modeOfMethodValue(e.target.value))}
          >
            {methods.includes('webauthn') && (
              <FormControlLabel value="webauthn" control={<Radio />} label="Authenticate with security key" />
            )}
            {methods.includes('totp') && (
              <FormControlLabel value="totp" control={<Radio />} label="Use authenticator app code" />
            )}
            {methods.includes('backup_code') && (
              <FormControlLabel value="backup_code" control={<Radio />} label="Use a backup code" />
            )}
          </RadioGroup>
        </FormControl>
        <Stack direction="row" spacing={2} sx={{ mt: 2 }}>
          <Button
            variant="contained"
            onClick={onContinue}
            fullWidth
          >
            Continue
          </Button>
          <Button variant="outlined" onClick={onCancel}>
            Back
          </Button>
        </Stack>
      </Paper>
    </Box>
  )
}

function renderSwitchLink({ twoFaSpent, multipleMethods, twoFaMode, onChooseDifferent, onUseBackup, onUseTotp }: {
  twoFaSpent: boolean
  multipleMethods: boolean
  twoFaMode: TwoFaMode
  onChooseDifferent: () => void
  onUseBackup: () => void
  onUseTotp: () => void
}) {
  if (!twoFaSpent && multipleMethods) {
    return (
      <Link component="button" type="button" variant="body2" onClick={onChooseDifferent}>
        Choose a different method
      </Link>
    )
  }
  if (!twoFaSpent && twoFaMode === 'totp') {
    return (
      <Link component="button" type="button" variant="body2" onClick={onUseBackup}>
        Use backup code instead
      </Link>
    )
  }
  if (!twoFaSpent && twoFaMode === 'backup') {
    return (
      <Link component="button" type="button" variant="body2" onClick={onUseTotp}>
        Use authenticator code instead
      </Link>
    )
  }
  return <Box />
}

export function TwoFactorChallenge({ challengeToken, availableMethods, onCancel }: TwoFactorChallengeProps) {
  const navigate = useNavigate()
  const setAuthenticated = useAuthStore((state) => state.setAuthenticated)
  const flagLowBackupCodes = useAuthStore((state) => state.flagLowBackupCodes)

  const methods = resolveMethods(availableMethods)
  const autoStartWebAuthn = methods.length === 1 && methods[0] === 'webauthn'

  const [twoFaMode, setTwoFaMode] = useState<TwoFaMode>(() => soleMethodMode(methods))
  const [methodChosen, setMethodChosen] = useState(() => methods.length === 1)
  const [totpCode, setTotpCode] = useState('')
  const [backupCode, setBackupCode] = useState('')
  const [twoFaError, setTwoFaError] = useState<string | null>(null)
  const [twoFaSpent, setTwoFaSpent] = useState(false)

  function completeSignIn(response: LoginResponse) {
    if (response.user) {
      clearBindingVerifier()
      setAuthenticated(response.user)
      if (response.lowBackupCodes) {
        flagLowBackupCodes()
        void navigate('/backup-codes-low', { replace: true })
        return
      }
      void navigate(POST_AUTH_LANDING_PATH, { replace: true })
    }
  }

  function reportFailure(error: Error, fallbackMessage: string) {
    const failure = classifyFailure(error, fallbackMessage)
    setTwoFaError(failure.message)
    if (failure.spent) setTwoFaSpent(true)
  }

  const verify2faMutation = useMutation({
    mutationFn: (payload: { totp?: string; backupCode?: string }) =>
      apiClient.auth.verify2fa({
        challengeToken,
        totp: payload.totp,
        backupCode: payload.backupCode,
        bindingVerifier: readBindingVerifier(),
      }),
    onSuccess: completeSignIn,
    onError: (error: Error) => reportFailure(error, 'Invalid code. Please try again.'),
  })

  const webAuthnAssertMutation = useMutation({
    mutationFn: async () => {
      const bindingVerifier = readBindingVerifier()
      const begin = await apiClient.auth.beginWebAuthnAssertion({ challengeToken, bindingVerifier })
      const options = JSON.parse(begin.optionsJson)
      const assertion = await startAuthentication({ optionsJSON: options })
      return apiClient.auth.verifyWebAuthnAssertion({
        challengeToken: begin.challengeToken,
        assertionResponseJson: JSON.stringify(assertion),
        bindingVerifier,
      })
    },
    onSuccess: completeSignIn,
    onError: (error: Error) => reportFailure(error, 'Security key authentication failed. Please try again.'),
  })

  const { mutate: startWebAuthnAssertion } = webAuthnAssertMutation
  const webAuthnInProgress = webAuthnAssertMutation.isPending

  const autoStartedRef = useRef(false)
  useEffect(() => {
    if (!autoStartWebAuthn || autoStartedRef.current) {
      return
    }
    autoStartedRef.current = true
    startWebAuthnAssertion()
  }, [autoStartWebAuthn, startWebAuthnAssertion])

  function startWebAuthn() {
    setTwoFaError(null)
    startWebAuthnAssertion()
  }

  function handleVerify2fa(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setTwoFaError(null)
    if (twoFaMode === 'totp') {
      verify2faMutation.mutate({ totp: totpCode })
    } else {
      verify2faMutation.mutate({ backupCode })
    }
  }

  if (!methodChosen && methods.length > 1) {
    return renderMethodChooser({
      methods,
      twoFaMode,
      onModeChange: setTwoFaMode,
      onContinue: () => {
        setMethodChosen(true)
        if (twoFaMode === 'webauthn') {
          startWebAuthn()
        }
      },
      onCancel,
    })
  }

  return (
    <Box
      sx={{
        minHeight: '100vh',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
        bgcolor: 'background.default',
      }}
    >
      <Paper
        elevation={2}
        sx={{
          width: '100%',
          maxWidth: 440,
          p: { xs: 3, sm: 4 },
          borderRadius: 2,
        }}
      >
        <Stack spacing={0.5} sx={{ mb: 3 }}>
          <Typography variant="overline" color="primary" sx={{ fontWeight: 700, letterSpacing: 1.5 }}>
            Two-factor authentication
          </Typography>
          <Typography variant="h5" color="textPrimary" sx={{ fontWeight: 700 }}>
            {twoFaTitle(twoFaMode)}
          </Typography>
        </Stack>

        <Box component="form" onSubmit={handleVerify2fa}>
          <Stack spacing={2}>
            {twoFaMode === 'totp' && (
              <TextField
                label="Authenticator code"
                value={totpCode}
                onChange={(e) => setTotpCode(e.target.value)}
                slotProps={{ htmlInput: { maxLength: 6, pattern: '[0-9]*', inputMode: 'numeric' } }}
                placeholder="000000"
                autoFocus
                fullWidth
                size="small"
                disabled={twoFaSpent}
              />
            )}
            {twoFaMode === 'backup' && (
              <TextField
                label="Backup code"
                value={backupCode}
                onChange={(e) => setBackupCode(e.target.value)}
                slotProps={{ htmlInput: { maxLength: 11, pattern: '[A-Z2-9]{5}-[A-Z2-9]{5}' } }}
                placeholder="XXXXX-XXXXX"
                autoFocus
                fullWidth
                size="small"
                disabled={twoFaSpent}
              />
            )}
            {twoFaMode === 'webauthn' && (
              <Typography variant="body2" color="textSecondary">
                {webAuthnInProgress
                  ? 'Follow the browser prompt to authenticate with your security key…'
                  : 'Press "Retry" to start the security key prompt again.'}
              </Typography>
            )}

            {twoFaError && <Alert severity="error">{twoFaError}</Alert>}

            {twoFaMode !== 'webauthn' && (
              <Button
                type="submit"
                variant="contained"
                color="primary"
                fullWidth
                disabled={isVerifyDisabled(twoFaMode, verify2faMutation.isPending, twoFaSpent, totpCode, backupCode)}
                sx={{ py: 1.25 }}
              >
                {verify2faMutation.isPending ? 'Verifying…' : 'Verify'}
              </Button>
            )}
            {twoFaMode === 'webauthn' && !twoFaSpent && (
              <Button
                type="button"
                variant="contained"
                color="primary"
                fullWidth
                onClick={startWebAuthn}
                disabled={webAuthnInProgress}
                sx={{ py: 1.25 }}
              >
                {webAuthnInProgress ? 'Waiting for security key…' : 'Retry security key'}
              </Button>
            )}

            <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
              {renderSwitchLink({
                twoFaSpent,
                multipleMethods: methods.length > 1,
                twoFaMode,
                onChooseDifferent: () => {
                  setMethodChosen(false)
                  setTwoFaError(null)
                  setTotpCode('')
                  setBackupCode('')
                  webAuthnAssertMutation.reset()
                },
                onUseBackup: () => {
                  setTwoFaMode('backup')
                  setTotpCode('')
                  setTwoFaError(null)
                },
                onUseTotp: () => {
                  setTwoFaMode('totp')
                  setBackupCode('')
                  setTwoFaError(null)
                },
              })}
              <Link
                component="button"
                type="button"
                variant="body2"
                color="text.secondary"
                onClick={onCancel}
              >
                Back to login
              </Link>
            </Box>
          </Stack>
        </Box>
      </Paper>
    </Box>
  )
}
