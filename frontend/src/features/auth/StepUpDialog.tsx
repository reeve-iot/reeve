import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import { startAuthentication } from '@simplewebauthn/browser'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { createEphemeralBindingVerifier } from './challengeBinding'
import { readStateFromAuthorizationUrl, rememberProviderHandoff, stepUpRouteIdentity } from './stepUpProviderRoundTrip'

export type StepUpPurpose =
  | 'disable_2fa'
  | 'revoke_credential'
  | 'regenerate_backup_codes'
  | 'add_factor'
  | 'create_password'
  | 'reveal_secret'

export interface StepUpDialogProps {
  open: boolean
  purpose: StepUpPurpose
  resumeContext?: Record<string, string>
  notice?: string
  onConfirmed: (stepUpToken: string) => void
  onCancel: () => void
}

type StepUpFailure = 'begin_failed' | 'refused' | 'expired' | 'unverified'

const USER_VERIFICATION_REQUIRED = 'user_verification_required'

const FAILURE_MESSAGES: Record<StepUpFailure, string> = {
  begin_failed: 'This confirmation could not be started. Check your connection and try again.',
  refused: 'That was not accepted. Check the code and try again, or start a new confirmation.',
  expired: 'This confirmation has expired. Start a new one to continue.',
  unverified:
    "Your device didn't check it was you. Unlock it with your fingerprint, face or screen lock, "
    + 'then try again.',
}

const CHALLENGE_TTL_MS = 5 * 60 * 1000

const PROMPTS: Record<StepUpPurpose, string> = {
  disable_2fa: 'Confirm with your second factor before turning two-factor authentication off.',
  revoke_credential: 'Confirm with your second factor before removing this security key.',
  regenerate_backup_codes: 'Confirm with your second factor before issuing new backup codes.',
  add_factor: "Confirm it's you before adding a new way to sign in to this account.",
  create_password: "Confirm it's you before setting a password on this account.",
  reveal_secret: 'Confirm with a fresh sign-in check before revealing this stored secret once.',
}

const NO_METHODS_MESSAGES = {
  factor_not_verifiable_here:
    'This server cannot check the security key registered on your account, so there is no way to '
    + 'confirm it here. Your key and your account are fine — the server is missing its WebAuthn '
    + 'setting. Ask whoever operates this Reeve server to set it, and this will start working again.',

  no_sign_in_method:
    "There is nothing on this account to confirm it's you with — no password, no authenticator app "
    + 'and no usable identity provider. An operator has to restore a way in before this can be done; '
    + 'the procedure is in docs/architecture/security/authentication.md. Nobody should set a password on your behalf — you '
    + 'set your own once you can sign in again.',
} as const

const NO_METHODS_FALLBACK =
  "This account cannot confirm it's you on this server right now. Nothing you can do here will "
  + 'change that — ask whoever operates this Reeve server to look at it.'

function describeNoMethods(reason: string | null | undefined): string {
  if (reason === null || reason === undefined) {
    return NO_METHODS_FALLBACK
  }
  return NO_METHODS_MESSAGES[reason as keyof typeof NO_METHODS_MESSAGES] ?? NO_METHODS_FALLBACK
}

export function StepUpDialog({ open, ...bodyProps }: StepUpDialogProps) {
  if (!open) {
    return null
  }
  return <StepUpDialogBody {...bodyProps} />
}

function StepUpDialogBody({ purpose, resumeContext, notice, onConfirmed, onCancel }: Omit<StepUpDialogProps, 'open'>) {
  const [challengeToken, setChallengeToken] = useState<string | null>(null)
  const [methods, setMethods] = useState<string[]>([])
  const [noMethodsReason, setNoMethodsReason] = useState<string | null>(null)
  const [failure, setFailure] = useState<StepUpFailure | null>(null)
  const [totp, setTotp] = useState('')
  const [backupCode, setBackupCode] = useState('')
  const [password, setPassword] = useState('')

  const providerOffered = methods.includes('provider')
  const loginOptionsQuery = useQuery({
    queryKey: queryKeys.auth.loginOptions,
    queryFn: ({ signal }) => apiClient.auth.getLoginOptions(signal),
    enabled: providerOffered,
  })
  const providers = loginOptionsQuery.data?.oidcProviders ?? []
  const providerLabel = providers.length === 1
    ? `Continue with ${providers[0].name}`
    : 'Continue with your identity provider'

  const challengeMintedAtRef = useRef<number | null>(null)

  function challengeIsCertainlyDead(): boolean {
    const mintedAt = challengeMintedAtRef.current
    return mintedAt === null || Date.now() - mintedAt > CHALLENGE_TTL_MS
  }

  function reportRefusal(error: unknown) {
    if (error instanceof Error && error.message === USER_VERIFICATION_REQUIRED) {
      setFailure('unverified')
      return
    }

    const dead = challengeIsCertainlyDead()
    if (dead) {
      setChallengeToken(null)
    }
    setFailure(dead ? 'expired' : 'refused')
  }

  const bindingVerifierRef = useRef<string | null>(null)

  const beginMutation = useMutation({
    mutationFn: () => {
      const bindingVerifier = createEphemeralBindingVerifier()
      bindingVerifierRef.current = bindingVerifier
      return apiClient.auth.beginStepUp({ purpose, bindingVerifier })
    },
    onSuccess: (data) => {
      setChallengeToken(data.challengeToken)
      challengeMintedAtRef.current = Date.now()
      setMethods(data.availableMethods)
      setNoMethodsReason(data.noMethodsReason ?? null)
      setFailure(null)
    },
    onError: () => setFailure('begin_failed'),
  })

  function completeStepUp(stepUpToken: string) {
    onConfirmed(stepUpToken)
  }

  const verifyMutation = useMutation({
    mutationFn: (payload: { totp?: string; backupCode?: string }) =>
      apiClient.auth.verifyStepUp({
        challengeToken: challengeToken ?? '',
        totp: payload.totp,
        backupCode: payload.backupCode,
        bindingVerifier: bindingVerifierRef.current ?? undefined,
      }),
    onSuccess: (data) => completeStepUp(data.stepUpToken),
    onError: reportRefusal,
  })

  const passwordMutation = useMutation({
    mutationFn: (value: string) =>
      apiClient.auth.verifyStepUpPassword({
        challengeToken: challengeToken ?? '',
        password: value,
        bindingVerifier: bindingVerifierRef.current ?? undefined,
      }),
    onSuccess: (data) => completeStepUp(data.stepUpToken),
    onError: reportRefusal,
  })

  const providerMutation = useMutation({
    mutationFn: async () => {
      const bindingVerifier = bindingVerifierRef.current
      if (bindingVerifier === null) {
        throw new Error('no binding verifier for this ceremony')
      }
      const begin = await apiClient.auth.beginStepUpProvider({
        challengeToken: challengeToken ?? '',
        bindingVerifier,
      })
      const state = readStateFromAuthorizationUrl(begin.authorizationUrl)
      if (state === null) {
        throw new Error('authorization url carried no state')
      }
      rememberProviderHandoff({
        state,
        bindingVerifier,
        returnTo: stepUpRouteIdentity(`${window.location.pathname}${window.location.search}`),
        purpose,
        resumeContext,
      })
      window.location.assign(begin.authorizationUrl)
    },
    onError: reportRefusal,
  })

  const assertMutation = useMutation({
    mutationFn: async () => {
      const bindingVerifier = bindingVerifierRef.current ?? undefined
      const begin = await apiClient.auth.beginStepUpAssertion({
        challengeToken: challengeToken ?? '',
        bindingVerifier,
      })
      const options = JSON.parse(begin.optionsJson)
      const assertion = await startAuthentication({ optionsJSON: options })
      return apiClient.auth.verifyStepUpAssertion({
        challengeToken: begin.challengeToken,
        assertionResponseJson: JSON.stringify(assertion),
        bindingVerifier,
      })
    },
    onSuccess: (data) => completeStepUp(data.stepUpToken),
    onError: reportRefusal,
  })

  const { mutate: beginStepUp } = beginMutation
  const startedRef = useRef(false)
  useEffect(() => {
    if (startedRef.current) {
      return
    }
    startedRef.current = true
    beginStepUp()
  }, [beginStepUp])

  const busy = beginMutation.isPending
    || verifyMutation.isPending
    || assertMutation.isPending
    || passwordMutation.isPending
    || providerMutation.isPending

  const totpOffered = methods.includes('totp')
  const backupOffered = methods.includes('backup_code')
  const passwordOffered = methods.includes('password')
  const hasTypedAnswer = (totpOffered && totp.trim() !== '')
    || (backupOffered && backupCode.trim() !== '')
    || (passwordOffered && password !== '')

  const hasAnswerableField = totpOffered || backupOffered || passwordOffered

  const noMethodsOffered = challengeToken !== null && methods.length === 0

  const canSubmit = challengeToken !== null && !busy && hasTypedAnswer

  function restartCeremony() {
    setChallengeToken(null)
    setMethods([])
    setNoMethodsReason(null)
    setTotp('')
    setBackupCode('')
    setPassword('')
    setFailure(null)
    challengeMintedAtRef.current = null
    beginStepUp()
  }

  function handleSubmit(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!canSubmit) {
      return
    }
    setFailure(null)
    if (totpOffered && totp.trim() !== '') {
      verifyMutation.mutate({ totp: totp.trim() })
      return
    }
    if (backupOffered && backupCode.trim() !== '') {
      verifyMutation.mutate({ backupCode: backupCode.trim() })
      return
    }
    passwordMutation.mutate(password)
  }

  return (
    <Dialog open onClose={onCancel} maxWidth="xs" fullWidth>
      <DialogTitle>Confirm it&apos;s you</DialogTitle>
      <Box component="form" onSubmit={handleSubmit}>
        <DialogContent>
          <Stack spacing={2}>
            <DialogContentText>{PROMPTS[purpose]}</DialogContentText>
            {notice && <Alert severity="warning">{notice}</Alert>}

            {failure !== null && (
              <Alert
                severity="error"
                action={
                  <Button color="inherit" size="small" onClick={restartCeremony} disabled={busy}>
                    {failure === 'refused' ? 'Start over' : 'Try again'}
                  </Button>
                }
              >
                {FAILURE_MESSAGES[failure]}
              </Alert>
            )}

            {beginMutation.isPending && (
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                <CircularProgress size={24} aria-label="Loading" />
                <DialogContentText>Starting your confirmation…</DialogContentText>
              </Stack>
            )}

            {methods.includes('webauthn') && (
              <Button
                variant="outlined"
                onClick={() => {
                  setFailure(null)
                  assertMutation.mutate()
                }}
                disabled={busy}
              >
                {assertMutation.isPending ? 'Waiting for your passkey…' : 'Use your passkey'}
              </Button>
            )}

            {totpOffered && (
              <TextField
                label="Authenticator code"
                value={totp}
                onChange={(e) => setTotp(e.target.value)}
                slotProps={{ htmlInput: { maxLength: 6, pattern: '[0-9]*', inputMode: 'numeric' } }}
                placeholder="000000"
                autoFocus
                fullWidth
                size="small"
                disabled={busy}
              />
            )}

            {backupOffered && (
              <TextField
                label="Backup code"
                value={backupCode}
                onChange={(e) => setBackupCode(e.target.value)}
                autoFocus={!totpOffered}
                fullWidth
                size="small"
                disabled={busy}
              />
            )}

            {passwordOffered && (
              <TextField
                label="Account password"
                type="password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                autoComplete="current-password"
                autoFocus={!totpOffered && !backupOffered}
                fullWidth
                size="small"
                disabled={busy}
              />
            )}

            {providerOffered && (
              <Button
                variant="outlined"
                onClick={() => {
                  setFailure(null)
                  providerMutation.mutate()
                }}
                disabled={busy || loginOptionsQuery.isPending}
              >
                {providerMutation.isPending ? 'Taking you to sign in…' : providerLabel}
              </Button>
            )}

            {noMethodsOffered && (
              <Alert severity="info">{describeNoMethods(noMethodsReason)}</Alert>
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={onCancel} disabled={busy}>
            Cancel
          </Button>
          {hasAnswerableField && (
            <Button type="submit" variant="contained" disabled={!canSubmit}>
              {verifyMutation.isPending || passwordMutation.isPending ? 'Confirming…' : 'Confirm'}
            </Button>
          )}
        </DialogActions>
      </Box>
    </Dialog>
  )
}
