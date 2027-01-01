import { useState, type Dispatch, type SetStateAction } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControlLabel from '@mui/material/FormControlLabel'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Tab from '@mui/material/Tab'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Tabs from '@mui/material/Tabs'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import { QRCodeSVG } from 'qrcode.react'
import { startRegistration } from '@simplewebauthn/browser'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { apiClient } from '../../lib/api'
import { copyToClipboard } from '../../lib/clipboard'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { StepUpDialog } from './StepUpDialog'
import type { StepUpPurpose } from './StepUpDialog'
import { useAuthStore, useIsCapabilityOn } from './authStore'
import { STEP_UP_ACTION_FAILED_MESSAGE, describeGatedFailure } from './stepUpRetry'
import { useReturnedStepUpProof } from './useReturnedStepUpProof'
import { matchesStepUpActionContext } from './stepUpActionContext'
import type { TotpStatusResponse, WebAuthnCredentialResponse } from '../../contracts/generated/identity'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'

type EnrollStep = 'scan' | 'verify' | 'backup-codes'

type SecurityTab = 'password' | 'authenticator' | 'webauthn'

type PendingStepUp =
  | { purpose: 'disable_2fa'; password: string }
  | { purpose: 'revoke_credential'; password: string; credentialId: string }
  | { purpose: 'regenerate_backup_codes'; password: string }
  | { purpose: 'add_factor'; step: 'totp-begin' }
  | { purpose: 'add_factor'; step: 'totp-confirm'; totp: string }
  | { purpose: 'add_factor'; step: 'webauthn-name' }
  | { purpose: 'add_factor'; step: 'webauthn'; friendlyName: string }
  | { purpose: 'create_password'; newPassword: string; confirmNewPassword: string }

function safeStepUpContext(pending: PendingStepUp): Record<string, string> | undefined {
  if ('credentialId' in pending) return { credentialId: pending.credentialId }
  if ('step' in pending) return { flow: pending.step.startsWith('totp') ? 'totp' : 'webauthn' }
  return undefined
}

function isStatus(error: Error, status: number): boolean {
  return error instanceof ApiError && error.status === status
}

const STEP_UP_ANNOUNCEMENT =
  'After your password, you will be asked to confirm with a code from your authenticator app or a '
  + 'backup code. Confirming with a backup code uses that code up.'

const SECURITY_STEP_UP_PURPOSES: readonly StepUpPurpose[] = [
  'disable_2fa', 'revoke_credential', 'regenerate_backup_codes', 'add_factor', 'create_password',
]
const STEP_UP_PURPOSE_LABELS: Record<StepUpPurpose, string> = {
  disable_2fa: 'disable two-factor authentication',
  revoke_credential: 'remove a security key',
  regenerate_backup_codes: 'regenerate backup codes',
  add_factor: 'add a sign-in method',
  create_password: 'create a password',
  reveal_secret: 'reveal a stored secret',
}

function isWebAuthnNotConfigured(error: Error | null): boolean {
  return error instanceof ApiError && error.status === 503 && error.message === 'webauthn_not_configured'
}

function renderReturnedStepUpAlerts(
  returnedStepUp: ReturnType<typeof useReturnedStepUpProof>,
  returnedProofUsed: boolean,
  stepUpContextMismatch: boolean,
) {
  return (
    <>
      {returnedStepUp.kind === 'proof' && !returnedProofUsed && (
        <Alert severity="success" sx={{ mb: 2 }}>
          Confirmation for {STEP_UP_PURPOSE_LABELS[returnedStepUp.proof.purpose]} is ready. Choose the action again to continue; it will use this one-time proof.
        </Alert>
      )}
      {stepUpContextMismatch && (
        <Alert severity="warning" sx={{ mb: 2 }}>
          That confirmation was for a different action and cannot be reused here. Confirm this action separately.
        </Alert>
      )}
      {returnedStepUp.kind === 'expired' && (
        <Alert severity="warning" sx={{ mb: 2 }}>That confirmation expired. Start the action again.</Alert>
      )}
      {returnedStepUp.kind === 'mismatch' && (
        <Alert severity="error" sx={{ mb: 2 }}>That confirmation did not match this action and was discarded.</Alert>
      )}
    </>
  )
}

function protectionSeverity(twoFactorEnabled: boolean, remainingBackupCodes: number): 'info' | 'warning' | 'success' {
  if (!twoFactorEnabled) return 'info'
  return remainingBackupCodes === 0 ? 'warning' : 'success'
}

function protectionMessage(twoFactorEnabled: boolean, remainingBackupCodes: number): string {
  if (!twoFactorEnabled) return 'Set up an authenticator app or a security key below.'
  if (remainingBackupCodes === 0) {
    return 'Every backup code has been used. Lose the device you sign in with and there is no way '
      + 'back into this account. Generate a new set now.'
  }
  return `${remainingBackupCodes} backup `
    + `${remainingBackupCodes === 1 ? 'code' : 'codes'} left.`
}

function describeProtection(status: TotpStatusResponse, twoFactorEnabled: boolean): string {
  const hasPasskeys = (status.activePasskeys ?? 0) > 0
  if (!twoFactorEnabled) return 'Two-factor sign-in is off. Your password alone signs you in.'
  if (hasPasskeys && status.confirmed) {
    return 'Two-factor sign-in is on, protected by a security key and an authenticator app.'
  }
  if (hasPasskeys) return 'Two-factor sign-in is on, protected by a security key.'
  return 'Two-factor sign-in is on, protected by an authenticator app.'
}

interface ProtectionAlertProps {
  status: TotpStatusResponse
  twoFactorEnabled: boolean
  selfServiceOn: boolean
  onRegenerate: () => void
}

function renderProtectionAlert({ status, twoFactorEnabled, selfServiceOn, onRegenerate }: ProtectionAlertProps) {
  return (
    <Alert
      severity={protectionSeverity(twoFactorEnabled, status.remainingBackupCodes)}
      sx={{ mb: 3 }}
      action={twoFactorEnabled ? (
        <Button
          size="small"
          variant={status.remainingBackupCodes === 0 ? 'contained' : 'outlined'}
          disabled={!selfServiceOn}
          title={selfServiceOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          onClick={onRegenerate}
        >
          Generate new codes
        </Button>
      ) : undefined}
    >
      <AlertTitle>{describeProtection(status, twoFactorEnabled)}</AlertTitle>
      {protectionMessage(twoFactorEnabled, status.remainingBackupCodes)}
    </Alert>
  )
}

type PasswordForm = { currentPassword: string; newPassword: string; confirmNewPassword: string }

interface PasswordTabProps {
  passwordMode: 'change' | 'create'
  pwForm: PasswordForm
  pwError: string | null
  pwSuccess: boolean
  selfServiceOn: boolean
  createPending: boolean
  changePending: boolean
  setPwForm: Dispatch<SetStateAction<PasswordForm>>
  setPwSuccess: (value: boolean) => void
  onSubmit: (event: React.SubmitEvent<HTMLFormElement>) => void
}

function renderPasswordTab(props: PasswordTabProps) {
  const { passwordMode, pwForm, pwError, pwSuccess, selfServiceOn, createPending, changePending, setPwForm, setPwSuccess, onSubmit } = props
  return (
      <Box component="form" onSubmit={onSubmit}>
        <Typography variant="h6" gutterBottom>
          {passwordMode === 'create' ? 'Create password' : 'Change password'}
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          {passwordMode === 'create'
            ? 'This account signs in through an identity provider and has no password yet. '
              + "You will be asked to confirm it's you before the password is set, and every "
              + 'session will be signed out afterwards. '
            : 'Enter your current password to confirm your identity, then choose a new password. '}
          Password must be at least 8 characters and contain characters from at least 3 of:
          lowercase letters, uppercase letters, digits, symbols.
        </Typography>
        <Stack spacing={2} sx={{ maxWidth: 400 }}>
          {pwError && <Alert severity="error">{pwError}</Alert>}
          {pwSuccess && (
            <Alert severity="success">
              {passwordMode === 'create'
                ? 'Password set. Sign in again with it to continue.'
                : 'Password changed successfully.'}
            </Alert>
          )}
          {passwordMode === 'change' && (
            <TextField
              label="Current password"
              type="password"
              value={pwForm.currentPassword}
              onChange={(e) => setPwForm((f) => ({ ...f, currentPassword: e.target.value }))}
              autoComplete="current-password"
              fullWidth
              size="small"
            />
          )}
          <TextField
            label={passwordMode === 'create' ? 'Create password' : 'New password'}
            type="password"
            value={pwForm.newPassword}
            onChange={(e) => { setPwForm((f) => ({ ...f, newPassword: e.target.value })); setPwSuccess(false) }}
            autoComplete="new-password"
            fullWidth
            size="small"
          />
          <TextField
            label={passwordMode === 'create' ? 'Confirm password' : 'Confirm new password'}
            type="password"
            value={pwForm.confirmNewPassword}
            onChange={(e) => setPwForm((f) => ({ ...f, confirmNewPassword: e.target.value }))}
            autoComplete="new-password"
            fullWidth
            size="small"
          />
          <Button
            type="submit"
            variant="contained"
            title={selfServiceOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            disabled={
              !selfServiceOn
              || changePending
              || createPending
              || (passwordMode === 'change' && !pwForm.currentPassword)
              || !pwForm.newPassword
            }
            sx={{ alignSelf: 'flex-start' }}
          >
            {passwordMode === 'create'
              ? (createPending ? 'Saving…' : 'Create password')
              : (changePending ? 'Saving…' : 'Change password')}
          </Button>
        </Stack>
      </Box>
  )
}

interface AuthenticatorTabProps {
  statusQuery: { isPending: boolean; isError: boolean; data: TotpStatusResponse | undefined }
  twoFactorEnabled: boolean
  selfServiceOn: boolean
  onDisable: () => void
  onEnroll: () => void
}

function renderAuthenticatorTab({ statusQuery, twoFactorEnabled, selfServiceOn, onDisable, onEnroll }: AuthenticatorTabProps) {
  return (
      <Box>
        <Typography variant="h6" gutterBottom>
          Two-factor authentication (TOTP)
        </Typography>

        {statusQuery.isPending && <CircularProgress size={24} />}
        {statusQuery.isError && (
          <Alert severity="error">Failed to load 2FA status.</Alert>
        )}

        {statusQuery.data && (
          <Stack spacing={2}>
            {statusQuery.data.confirmed ? (
              <>
                <Alert severity="success">
                  An authenticator app is set up. Last used:{' '}
                  <Timestamp value={statusQuery.data.lastUsedAt} fallback="never" />
                  .
                </Alert>
                <Button
                  variant="outlined"
                  color="error"
                  disabled={!selfServiceOn}
                  title={selfServiceOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                  onClick={onDisable}
                  sx={{ alignSelf: 'flex-start' }}
                >
                  Disable 2FA
                </Button>
              </>
            ) : (
              <>
                <Alert severity="info">
                  No authenticator app is set up on this account.
                  {twoFactorEnabled
                    ? ' You can add one as a second way to sign in.'
                    : ' Set one up to protect your account with a 6-digit code.'}
                </Alert>
                <Button
                  variant={twoFactorEnabled ? 'outlined' : 'contained'}
                  disabled={!selfServiceOn}
                  title={selfServiceOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                  onClick={onEnroll}
                  sx={{ alignSelf: 'flex-start' }}
                >
                  {twoFactorEnabled ? 'Add an authenticator app' : 'Enroll 2FA'}
                </Button>
              </>
            )}
          </Stack>
        )}
      </Box>
  )
}

interface WebAuthnTabProps {
  webAuthnQuery: { isPending: boolean; isError: boolean; data: WebAuthnCredentialResponse[] | undefined }
  webAuthnNotConfigured: boolean
  selfServiceOn: boolean
  canManageInstance: boolean
  onAdd: () => void
  onRename: (credential: WebAuthnCredentialResponse) => void
  onRevoke: (credential: WebAuthnCredentialResponse) => void
}

function renderWebAuthnTab(props: WebAuthnTabProps) {
  const { webAuthnQuery, webAuthnNotConfigured, selfServiceOn, canManageInstance, onAdd, onRename, onRevoke } = props
  return (
      <Box>
        <Stack direction="row" sx={{ mb: 2, justifyContent: 'space-between', alignItems: 'center' }}>
          <Typography variant="h6">Security keys (WebAuthn)</Typography>
          <Tooltip title={!selfServiceOn ? CAPABILITY_SWITCHED_OFF_TITLE : webAuthnNotConfigured ? 'This server has not enabled security keys.' : ''}>
            <span>
              <Button
                variant="contained"
                disabled={webAuthnNotConfigured || !selfServiceOn}
                onClick={onAdd}
              >
                Add security key
              </Button>
            </span>
          </Tooltip>
        </Stack>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Add hardware security keys or platform authenticators (Windows Hello, Touch ID, Face ID)
          as a phishing-resistant second factor. You can enrol multiple keys; any one of them logs
          you in.
        </Typography>
        {webAuthnQuery.isPending && <CircularProgress size={24} />}
        {webAuthnNotConfigured && (
          <Alert severity="info">
            <AlertTitle>Security keys are not enabled on this server</AlertTitle>
            Passkeys and hardware security keys let you sign in with your phone, laptop or a USB
            key instead of a code. Nothing is wrong with your account or your device — this Reeve
            server has not been configured to accept them.
            {canManageInstance ? (
              <>
                <Typography variant="body2" sx={{ mt: 1.5 }}>
                  You can turn them on. The backend needs one setting: the domain this deployment
                  is served on.
                </Typography>
                <Box
                  component="pre"
                  sx={{
                    mt: 1,
                    mb: 1,
                    p: 1,
                    overflowX: 'auto',
                    fontSize: '0.8rem',
                    bgcolor: 'action.hover',
                    borderRadius: 1,
                  }}
                >
                  {`Authentication__WebAuthn__RpId=${window.location.hostname}\nAuthentication__WebAuthn__RpName=Reeve`}
                </Box>
                <Typography variant="caption" color="textSecondary" component="div">
                  Restart the API afterwards. Full instructions, including the extra origins an
                  Android app needs, are in <code>docs/architecture/security/authentication.md</code>.
                </Typography>
              </>
            ) : (
              <Typography variant="body2" sx={{ mt: 1.5 }}>
                Ask whoever operates this Reeve server to enable them.
              </Typography>
            )}
          </Alert>
        )}
        {webAuthnQuery.isError && !webAuthnNotConfigured && (
          <Alert severity="error">Failed to load registered security keys.</Alert>
        )}
        {webAuthnQuery.data?.length === 0 && !webAuthnNotConfigured && (
          <Alert severity="info">No security keys registered yet.</Alert>
        )}
        {webAuthnQuery.data && webAuthnQuery.data.length > 0 && (
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell sx={{ fontWeight: 600 }}>Name</TableCell>
                <TableCell sx={{ fontWeight: 600 }}>Transports</TableCell>
                <TableCell sx={{ fontWeight: 600 }}>Added</TableCell>
                <TableCell sx={{ fontWeight: 600 }}>Last used</TableCell>
                <TableCell />
              </TableRow>
            </TableHead>
            <TableBody>
              {webAuthnQuery.data.map((cred) => (
                <TableRow key={cred.id}>
                  <TableCell>{cred.friendlyName}</TableCell>
                  <TableCell>
                    <Stack direction="row" spacing={0.5}>
                      {cred.transports.length === 0 && (
                        <Typography variant="caption" color="textSecondary">—</Typography>
                      )}
                      {cred.transports.map((t) => (
                        <Chip key={t} size="small" label={t} />
                      ))}
                    </Stack>
                  </TableCell>
                  <TableCell>
                    <Typography variant="caption" color="textSecondary">
                      <Timestamp value={cred.createdAt} />
                    </Typography>
                  </TableCell>
                  <TableCell>
                    <Typography variant="caption" color="textSecondary">
                      <Timestamp value={cred.lastUsedAt} fallback="—" />
                    </Typography>
                  </TableCell>
                  <TableCell sx={{ pr: 0, textAlign: 'right' }}>
                    <Tooltip title={selfServiceOn ? "Rename" : CAPABILITY_SWITCHED_OFF_TITLE}>
                      <span>
                      <IconButton
                        size="small"
                        aria-label={`Rename ${cred.friendlyName}`}
                        disabled={!selfServiceOn}
                        onClick={() => onRename(cred)}
                      >
                        <EditIcon fontSize="small" />
                      </IconButton>
                      </span>
                    </Tooltip>
                    <Tooltip title={selfServiceOn ? "Revoke" : CAPABILITY_SWITCHED_OFF_TITLE}>
                      <span>
                      <IconButton
                        size="small"
                        aria-label={`Revoke ${cred.friendlyName}`}
                        disabled={!selfServiceOn}
                        onClick={() => onRevoke(cred)}
                      >
                        <DeleteIcon fontSize="small" />
                      </IconButton>
                      </span>
                    </Tooltip>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </Box>
  )
}

function defaultSecurityTab(status: TotpStatusResponse): SecurityTab {
  return status.twoFactorEnabled && !status.confirmed ? 'webauthn' : 'authenticator'
}

export function SecuritySettingsPage() {
  const queryClient = useQueryClient()
  const [chosenTab, setChosenTab] = useState<SecurityTab | null>(null)
  const [enrollOpen, setEnrollOpen] = useState(false)
  const [disableOpen, setDisableOpen] = useState(false)
  const [enrollStep, setEnrollStep] = useState<EnrollStep>('scan')
  const [totpCode, setTotpCode] = useState('')
  const [backupCodes, setBackupCodes] = useState<string[]>([])
  const [qrCodeUrl, setQrCodeUrl] = useState('')
  const [secret, setSecret] = useState('')
  const [savedCodesChecked, setSavedCodesChecked] = useState(false)
  const [currentPassword, setCurrentPassword] = useState('')
  const [enrollError, setEnrollError] = useState<string | null>(null)
  const [disableError, setDisableError] = useState<string | null>(null)

  const [pendingStepUp, setPendingStepUp] = useState<PendingStepUp | null>(null)

  const [heldStepUp, setHeldStepUp] = useState<{
    purpose: StepUpPurpose
    token: string
    resumeContext?: Record<string, string>
  } | null>(null)
  const [returnedProofUsed, setReturnedProofUsed] = useState(false)
  const returnedStepUp = useReturnedStepUpProof(SECURITY_STEP_UP_PURPOSES, returnedProofUsed)
  const [stepUpContextMismatch, setStepUpContextMismatch] = useState(false)

  const [passwordModeCorrection, setPasswordModeCorrection] = useState<'change' | 'create' | null>(null)

  const [regenerateOpen, setRegenerateOpen] = useState(false)
  const [regeneratePassword, setRegeneratePassword] = useState('')
  const [regenerateError, setRegenerateError] = useState<string | null>(null)

  const [waAddOpen, setWaAddOpen] = useState(false)
  const [waFriendlyName, setWaFriendlyName] = useState('')
  const [waAddError, setWaAddError] = useState<string | null>(null)
  const [waRevokeOpen, setWaRevokeOpen] = useState<{ id: string; name: string } | null>(null)
  const [waRevokePassword, setWaRevokePassword] = useState('')
  const [waRevokeError, setWaRevokeError] = useState<string | null>(null)
  const [waRenameOpen, setWaRenameOpen] = useState<{ id: string; name: string } | null>(null)
  const [waRenameValue, setWaRenameValue] = useState('')
  const [revealedCodes, setRevealedCodes] = useState<string[]>([])
  const [revealedCodesAcknowledged, setRevealedCodesAcknowledged] = useState(false)
  const [revealedCodesSource, setRevealedCodesSource] = useState<'passkey' | 'regenerated'>('passkey')
  const [waEnrollmentUnavailable, setWaEnrollmentUnavailable] = useState(false)

  const selfServiceOn = useIsCapabilityOn('accountSelfService')
  const canManageInstance = useAuthStore((state) => state.user?.permissions.includes('home.manage') ?? false)

  const [pwForm, setPwForm] = useState<PasswordForm>({ currentPassword: '', newPassword: '', confirmNewPassword: '' })
  const [pwError, setPwError] = useState<string | null>(null)
  const [pwSuccess, setPwSuccess] = useState(false)

  const changePasswordMutation = useMutation({
    mutationFn: () => apiClient.auth.changePassword(pwForm),
    onSuccess: () => {
      setPwForm({ currentPassword: '', newPassword: '', confirmNewPassword: '' })
      setPwError(null)
      setPwSuccess(true)
    },
    onError: (error: Error) => {
      setPwSuccess(false)
      if (isStatus(error, 409)) {
        setPasswordModeCorrection('create')
        setPwForm((f) => ({ ...f, currentPassword: '' }))
        setPwError(null)
        return
      }
      setPwError(error.message || 'Failed to change password.')
    },
  })

  function handlePasswordChange(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setPwSuccess(false)
    if (pwForm.newPassword !== pwForm.confirmNewPassword) {
      setPwError('The new password confirmation does not match.')
      return
    }
    if (!pwForm.newPassword) {
      setPwError('Enter a new password.')
      return
    }
    setPwError(null)
    if (passwordMode === 'create') {
      runGatedAction({
        purpose: 'create_password',
        newPassword: pwForm.newPassword,
        confirmNewPassword: pwForm.confirmNewPassword,
      })
      return
    }
    changePasswordMutation.mutate()
  }

  const statusQuery = useQuery({
    queryKey: queryKeys.auth.twoFaStatus,
    queryFn: ({ signal }) => apiClient.auth.get2faStatus(signal),
  })

  const twoFactorEnabled = Boolean(statusQuery.data
    && (statusQuery.data.twoFactorEnabled || statusQuery.data.confirmed))

  const hasPassword = statusQuery.data?.hasPassword ?? true

  const passwordMode: 'change' | 'create' = passwordModeCorrection ?? (hasPassword ? 'change' : 'create')

  if (chosenTab === null && statusQuery.data) {
    setChosenTab(defaultSecurityTab(statusQuery.data))
  }

  const tab: SecurityTab = chosenTab ?? 'authenticator'

  const webAuthnQuery = useQuery({
    queryKey: queryKeys.auth.webAuthnCredentials,
    queryFn: ({ signal }) => apiClient.auth.getWebAuthnCredentials(signal),
    retry: (failureCount, error) => !isWebAuthnNotConfigured(error) && failureCount < 1,
  })

  const webAuthnNotConfigured = isWebAuthnNotConfigured(webAuthnQuery.error) || waEnrollmentUnavailable

  const enrollMutation = useMutation({
    mutationFn: (stepUpToken: string) => apiClient.auth.enroll2fa({ stepUpToken }),
    onMutate: () => {
      setEnrollOpen(true)
    },
    onSuccess: (data) => {
      setQrCodeUrl(data.qrCodeUrl)
      setSecret(data.secret)
      setBackupCodes(data.backupCodes)
      setEnrollStep('scan')
      setEnrollError(null)
    },
    onError: (error: Error) => {
      if (isStatus(error, 409)) {
        setEnrollError('2FA is already enrolled. Disable it first.')
      } else {
        setEnrollError(reportGatedFailure(error, { purpose: 'add_factor', step: 'totp-begin' }))
      }
    },
  })

  const verifyEnrollMutation = useMutation({
    mutationFn: (payload: { totp: string; stepUpToken: string }) =>
      apiClient.auth.verifyEnrollment2fa(payload),
    onSuccess: () => {
      setEnrollStep('backup-codes')
      setEnrollError(null)
      setHeldStepUp(null)
    },
    onError: (error: Error) => {
      if (isStatus(error, 409)) {
        setEnrollStep('backup-codes')
        setEnrollError(null)
        setHeldStepUp(null)
        return
      }
      const gated = describeGatedFailure(error)
      if (!gated.stepUpSurvived) {
        setEnrollError(reportGatedFailure(error, {
          purpose: 'add_factor', step: 'totp-confirm', totp: totpCode,
        }))
        return
      }
      setEnrollError('Invalid code. Please try again.')
    },
  })

  const disableMutation = useMutation({
    mutationFn: (payload: { password: string; stepUpToken: string }) =>
      apiClient.auth.disable2fa({ currentPassword: payload.password, stepUpToken: payload.stepUpToken }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.twoFaStatus })
      setDisableOpen(false)
      setCurrentPassword('')
      setDisableError(null)
      setHeldStepUp(null)
    },
    onError: (error: Error) => {
      setDisableError(reportGatedFailure(error))
    },
  })

  const regenerateMutation = useMutation({
    mutationFn: (payload: { password: string; stepUpToken: string }) =>
      apiClient.auth.regenerateBackupCodes({
        currentPassword: payload.password,
        stepUpToken: payload.stepUpToken,
      }),
    onSuccess: (data) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.twoFaStatus })
      setRegenerateOpen(false)
      setRegeneratePassword('')
      setRegenerateError(null)
      setHeldStepUp(null)
      setRevealedCodesSource('regenerated')
      setRevealedCodes(data.backupCodes)
      setRevealedCodesAcknowledged(false)
      setCopyOutcome(null)
    },
    onError: (error: Error) => {
      setRegenerateOpen(true)
      setRegenerateError(reportGatedFailure(error))
    },
  })

  const waAddMutation = useMutation({
    mutationFn: async ({ friendlyName, stepUpToken }: { friendlyName: string; stepUpToken: string }) => {
      const begin = await apiClient.auth.beginWebAuthnEnrollment({ friendlyName, stepUpToken })
      const options = JSON.parse(begin.optionsJson)
      const attestation = await startRegistration({ optionsJSON: options })
      return apiClient.auth.finishWebAuthnEnrollment({
        challengeToken: begin.challengeToken,
        attestationResponseJson: JSON.stringify(attestation),
        stepUpToken,
      })
    },
    onSuccess: (data) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.webAuthnCredentials })
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.twoFaStatus })
      setWaAddOpen(false)
      setWaFriendlyName('')
      setWaAddError(null)
      setHeldStepUp(null)
      if (data.backupCodes.length > 0) {
        setRevealedCodesSource('passkey')
        setRevealedCodes(data.backupCodes)
        setRevealedCodesAcknowledged(false)
        setCopyOutcome(null)
      }
    },
    onError: (error: Error) => {
      if (isWebAuthnNotConfigured(error)) {
        setWaEnrollmentUnavailable(true)
        setWaAddOpen(false)
        setWaFriendlyName('')
        setWaAddError(null)
        return
      }
      if (error.name === 'NotAllowedError') {
        setWaAddError('Registration was cancelled or timed out.')
        return
      }
      setWaAddError(reportGatedFailure(
        error,
        { purpose: 'add_factor', step: 'webauthn', friendlyName: waFriendlyName },
        'Failed to register security key.',
      ))
    },
  })

  const waRevokeMutation = useMutation({
    mutationFn: ({ id, password, stepUpToken }: { id: string; password: string; stepUpToken: string }) =>
      apiClient.auth.revokeWebAuthnCredential(id, { currentPassword: password, stepUpToken }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.webAuthnCredentials })
      setWaRevokeOpen(null)
      setWaRevokePassword('')
      setWaRevokeError(null)
      setHeldStepUp(null)
    },
    onError: (error: Error) => {
      setWaRevokeError(reportGatedFailure(error))
    },
  })

  const waRenameMutation = useMutation({
    mutationFn: ({ id, friendlyName }: { id: string; friendlyName: string }) =>
      apiClient.auth.renameWebAuthnCredential(id, { friendlyName }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.auth.webAuthnCredentials })
      setWaRenameOpen(null)
      setWaRenameValue('')
    },
  })

  function handleOpenEnroll() {
    setEnrollStep('scan')
    setTotpCode('')
    setEnrollError(null)
    setSavedCodesChecked(false)
    setCopyOutcome(null)
    runGatedAction({ purpose: 'add_factor', step: 'totp-begin' })
  }

  function handleCloseEnroll() {
    setEnrollOpen(false)
    setTotpCode('')
    setSecret('')
    setQrCodeUrl('')
    setBackupCodes([])
    setSavedCodesChecked(false)
    setCopyOutcome(null)
    setEnrollError(null)
    void queryClient.invalidateQueries({ queryKey: queryKeys.auth.twoFaStatus })
  }

  function handleVerifyEnroll() {
    runGatedAction({ purpose: 'add_factor', step: 'totp-confirm', totp: totpCode })
  }

  const [copyOutcome, setCopyOutcome] = useState<'copied' | 'failed' | null>(null)

  function copyCodes(codes: string[]) {
    void copyToClipboard(codes.join('\n')).then((ok) => setCopyOutcome(ok ? 'copied' : 'failed'))
  }

  function renderCopyOutcome(codes: string[]) {
    if (copyOutcome === 'copied') {
      return <Alert severity="success">All {codes.length} codes copied to the clipboard.</Alert>
    }
    if (copyOutcome === 'failed') {
      return (
        <Alert severity="warning">
          This browser would not let the page use the clipboard — that is normal on a server reached
          over plain http. Select the codes above and copy them by hand, or write them down, before
          you continue.
        </Alert>
      )
    }
    return null
  }

  function sendGatedAction(pending: PendingStepUp, stepUpToken: string) {
    switch (pending.purpose) {
      case 'disable_2fa':
        disableMutation.mutate({ password: pending.password, stepUpToken })
        return
      case 'revoke_credential':
        waRevokeMutation.mutate({ id: pending.credentialId, password: pending.password, stepUpToken })
        return
      case 'regenerate_backup_codes':
        regenerateMutation.mutate({ password: pending.password, stepUpToken })
        return
      case 'create_password':
        createPasswordMutation.mutate({
          newPassword: pending.newPassword,
          confirmNewPassword: pending.confirmNewPassword,
          stepUpToken,
        })
        return
      case 'add_factor':
        if (pending.step === 'totp-begin') {
          enrollMutation.mutate(stepUpToken)
        } else if (pending.step === 'totp-confirm') {
          verifyEnrollMutation.mutate({ totp: pending.totp, stepUpToken })
        } else if (pending.step === 'webauthn-name') {
          setWaAddOpen(true)
        } else {
          waAddMutation.mutate({ friendlyName: pending.friendlyName, stepUpToken })
        }
    }
  }

  function runGatedAction(pending: PendingStepUp) {
    const returnedProof = returnedStepUp.kind === 'proof' && !returnedProofUsed
      ? {
        purpose: returnedStepUp.proof.purpose,
        token: returnedStepUp.proof.token,
        resumeContext: returnedStepUp.proof.resumeContext,
      }
      : null
    const availableProof = heldStepUp ?? returnedProof
    if (
      availableProof !== null
      && availableProof.purpose === pending.purpose
      && matchesStepUpActionContext(availableProof.resumeContext, safeStepUpContext(pending))
    ) {
      if (returnedProof !== null) {
        setHeldStepUp(returnedProof)
        setReturnedProofUsed(true)
      }
      setStepUpContextMismatch(false)
      sendGatedAction(pending, availableProof.token)
      return
    }
    if (returnedProof !== null && returnedProof.purpose === pending.purpose) {
      setReturnedProofUsed(true)
      setStepUpContextMismatch(true)
    }
    setPendingStepUp(pending)
  }

  function handleStepUpConfirmed(stepUpToken: string) {
    const pending = pendingStepUp
    setPendingStepUp(null)
    if (pending === null) {
      return
    }
    setHeldStepUp({
      purpose: pending.purpose,
      token: stepUpToken,
      resumeContext: safeStepUpContext(pending),
    })
    setReturnedProofUsed(true)
    setStepUpContextMismatch(false)
    sendGatedAction(pending, stepUpToken)
  }

  function reportGatedFailure(
    error: Error,
    retry: PendingStepUp | null = null,
    fallback?: string,
  ): string {
    const failure = describeGatedFailure(error)
    if (!failure.stepUpSurvived) {
      setHeldStepUp(null)
      if (retry !== null) {
        setPendingStepUp(retry)
      }
      return failure.message
    }
    return fallback !== undefined && failure.message === STEP_UP_ACTION_FAILED_MESSAGE
      ? fallback
      : failure.message
  }

  const createPasswordMutation = useMutation({
    mutationFn: (payload: { newPassword: string; confirmNewPassword: string; stepUpToken: string }) =>
      apiClient.auth.createPassword(payload),
    onSuccess: () => {
      setPwForm({ currentPassword: '', newPassword: '', confirmNewPassword: '' })
      setPwError(null)
      setPwSuccess(true)
      setHeldStepUp(null)
    },
    onError: (error: Error) => {
      setPwSuccess(false)
      if (isStatus(error, 409)) {
        setPasswordModeCorrection('change')
        setPwError('This account already has a password. Enter it above to change it.')
        return
      }
      setPwError(reportGatedFailure(
        error,
        { purpose: 'create_password', newPassword: pwForm.newPassword, confirmNewPassword: pwForm.confirmNewPassword },
        'Failed to set a password.',
      ))
    },
  })

  return (
    <Box sx={{ maxWidth: 720, mx: 'auto', py: 4, px: 2 }}>
      {renderReturnedStepUpAlerts(returnedStepUp, returnedProofUsed, stepUpContextMismatch)}
      <Box sx={{ mb: 3 }}>
        <PageHeader title="Security" subtitle="Sign-in methods and recovery for your account." />
      </Box>
      {selfServiceOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 3 }} />}

      {statusQuery.data && renderProtectionAlert({
        status: statusQuery.data,
        twoFactorEnabled,
        selfServiceOn,
        onRegenerate: () => {
          setRegeneratePassword('')
          setRegenerateError(null)
          setRegenerateOpen(true)
        },
      })}

      <Paper elevation={2} sx={{ p: 0 }}>
        <Tabs
          value={tab}
          onChange={(_e, v: SecurityTab) => setChosenTab(v)}
          aria-label="Security settings tabs"
        >
          <Tab label={passwordMode === 'create' ? 'Create password' : 'Change password'} value="password" />
          <Tab label="Authenticator app" value="authenticator" />
          <Tab label="Security keys" value="webauthn" />
        </Tabs>
        <Box sx={{ p: 3 }}>
          {tab === 'password' && renderPasswordTab({
            passwordMode,
            pwForm,
            pwError,
            pwSuccess,
            selfServiceOn,
            createPending: createPasswordMutation.isPending,
            changePending: changePasswordMutation.isPending,
            setPwForm,
            setPwSuccess,
            onSubmit: handlePasswordChange,
          })}
          {tab === 'authenticator' && renderAuthenticatorTab({
            statusQuery,
            twoFactorEnabled,
            selfServiceOn,
            onDisable: () => setDisableOpen(true),
            onEnroll: handleOpenEnroll,
          })}
          {tab === 'webauthn' && renderWebAuthnTab({
            webAuthnQuery,
            webAuthnNotConfigured,
            selfServiceOn,
            canManageInstance,
            onAdd: () => {
              setWaFriendlyName('')
              setWaAddError(null)
              runGatedAction({ purpose: 'add_factor', step: 'webauthn-name' })
            },
            onRename: (cred) => {
              setWaRenameOpen({ id: cred.id, name: cred.friendlyName })
              setWaRenameValue(cred.friendlyName)
            },
            onRevoke: (cred) => {
              setWaRevokeOpen({ id: cred.id, name: cred.friendlyName })
              setWaRevokePassword('')
              setWaRevokeError(null)
            },
          })}
        </Box>
      </Paper>

      <Dialog open={enrollOpen} onClose={handleCloseEnroll} maxWidth="sm" fullWidth>
        <DialogTitle>Set up two-factor authentication</DialogTitle>
        <DialogContent>
          {!enrollMutation.isPending && enrollError === null && enrollStep === 'scan' && !qrCodeUrl && (
            <Alert severity="error">
              The server did not return a setup code. Close this and try again; if it keeps
              happening, ask whoever operates this Reeve server to check its logs.
            </Alert>
          )}

          {enrollMutation.isPending && (
            <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
              <CircularProgress />
            </Box>
          )}

          {enrollError && (
            <Alert severity="error" sx={{ mb: 2 }}>
              {enrollError}
            </Alert>
          )}

          {!enrollMutation.isPending && enrollStep === 'scan' && qrCodeUrl && (
            <Stack spacing={2}>
              <Typography>
                Scan the QR code below with your authenticator app (Google Authenticator, Authy,
                1Password, Bitwarden, etc.)
              </Typography>
              <Box sx={{ display: 'flex', justifyContent: 'center', py: 2 }}>
                <Box
                  sx={{
                    // eslint-disable-next-line no-restricted-syntax -- a QR quiet zone MUST stay white in both schemes: scanners need the dark-on-light contrast the spec mandates.
                    bgcolor: '#fff',
                    p: 1.5,
                    borderRadius: 1,
                    display: 'inline-block',
                  }}
                >
                  <QRCodeSVG
                    value={qrCodeUrl}
                    size={200}
                    role="img"
                    aria-label="2FA QR code"
                  />
                </Box>
              </Box>
              <Typography variant="body2" color="textSecondary">
                Or enter the secret manually:
              </Typography>
              <Typography
                component="code"
                sx={{
                  fontFamily: 'monospace',
                  fontSize: '0.9rem',
                  bgcolor: 'action.hover',
                  p: 1,
                  borderRadius: 1,
                  wordBreak: 'break-all',
                }}
              >
                {secret}
              </Typography>
              <Button variant="contained" onClick={() => setEnrollStep('verify')}>
                Next: verify code
              </Button>
            </Stack>
          )}

          {!enrollMutation.isPending && enrollStep === 'verify' && (
            <Stack spacing={2}>
              <Typography>
                Enter the 6-digit code from your authenticator app to confirm enrollment.
              </Typography>
              <TextField
                label="Verification code"
                value={totpCode}
                onChange={(e) => setTotpCode(e.target.value)}
                slotProps={{ htmlInput: { maxLength: 6, pattern: '[0-9]*', inputMode: 'numeric' } }}
                placeholder="000000"
                autoFocus
              />
              {verifyEnrollMutation.isPending && <CircularProgress size={24} />}
            </Stack>
          )}

          {enrollStep === 'backup-codes' && (
            <Stack spacing={2}>
              <Alert severity="warning">
                Save these backup codes in a safe place. Each code can only be used once. If you
                lose your authenticator device and all backup codes, only an administrator can
                remove your 2FA enrollment.
              </Alert>
              <Paper variant="outlined" sx={{ p: 2 }}>
                <Stack spacing={0.5}>
                  {backupCodes.map((code) => (
                    <Typography key={code} component="code" sx={{ fontFamily: 'monospace' }}>
                      {code}
                    </Typography>
                  ))}
                </Stack>
              </Paper>
              <Button variant="outlined" onClick={() => copyCodes(backupCodes)} size="small">
                Copy all codes
              </Button>
              {renderCopyOutcome(backupCodes)}
              <FormControlLabel
                control={
                  <Checkbox
                    checked={savedCodesChecked}
                    onChange={(e) => setSavedCodesChecked(e.target.checked)}
                  />
                }
                label="I have saved these backup codes in a secure location"
              />
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          {enrollStep !== 'backup-codes' && (
            <Button onClick={handleCloseEnroll}>Cancel</Button>
          )}
          {enrollStep === 'verify' && (
            <Button
              variant="contained"
              onClick={handleVerifyEnroll}
              disabled={totpCode.length !== 6 || verifyEnrollMutation.isPending}
            >
              Verify
            </Button>
          )}
          {enrollStep === 'backup-codes' && (
            <Button
              variant="contained"
              onClick={handleCloseEnroll}
              disabled={!savedCodesChecked}
            >
              Done
            </Button>
          )}
        </DialogActions>
      </Dialog>

      <Dialog open={disableOpen} onClose={() => setDisableOpen(false)} maxWidth="sm" fullWidth>
        <DialogTitle>Disable two-factor authentication</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography>Disabling 2FA will remove the extra security from your account.</Typography>
            <Typography>{STEP_UP_ANNOUNCEMENT}</Typography>
            {disableError && <Alert severity="error">{disableError}</Alert>}
            {hasPassword && (
              <TextField
                label="Current password"
                type="password"
                value={currentPassword}
                onChange={(e) => setCurrentPassword(e.target.value)}
                autoFocus
              />
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setDisableOpen(false); setDisableError(null); setCurrentPassword('') }}>
            Cancel
          </Button>
          <Button
            variant="contained"
            color="error"
            onClick={() => { setDisableError(null); runGatedAction({ purpose: 'disable_2fa', password: currentPassword }) }}
            disabled={(hasPassword && !currentPassword) || disableMutation.isPending}
          >
            Disable 2FA
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={waAddOpen} onClose={() => setWaAddOpen(false)} maxWidth="sm" fullWidth>
        <DialogTitle>Add security key</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography>
              Give your security key a label so you can recognise it later (e.g. "YubiKey work",
              "MacBook Touch ID").
            </Typography>
            <TextField
              label="Friendly name"
              value={waFriendlyName}
              onChange={(e) => setWaFriendlyName(e.target.value)}
              slotProps={{ htmlInput: { maxLength: 100 } }}
              autoFocus
            />
            {waAddError && <Alert severity="error">{waAddError}</Alert>}
            {waAddMutation.isPending && (
              <Typography variant="body2" color="textSecondary">
                Follow the browser prompt to register your security key.
              </Typography>
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setWaAddOpen(false); setWaFriendlyName(''); setWaAddError(null) }}>
            Cancel
          </Button>
          <Button
            variant="contained"
            onClick={() => {
              setWaAddError(null)
              runGatedAction({ purpose: 'add_factor', step: 'webauthn', friendlyName: waFriendlyName })
            }}
            disabled={waAddMutation.isPending || waFriendlyName.trim().length === 0}
          >
            {waAddMutation.isPending ? 'Registering…' : 'Add security key'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog
        open={regenerateOpen}
        onClose={() => { setRegenerateOpen(false); setRegeneratePassword(''); setRegenerateError(null) }}
        maxWidth="sm"
        fullWidth
      >
        <DialogTitle>Generate new backup codes</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography>
              This replaces every backup code you have now. Any list or printout you kept stops
              working the moment the new codes are issued.
            </Typography>
            <Typography>{STEP_UP_ANNOUNCEMENT}</Typography>
            {regenerateError && <Alert severity="error">{regenerateError}</Alert>}
            {hasPassword && (
              <TextField
                label="Current password"
                type="password"
                value={regeneratePassword}
                onChange={(e) => setRegeneratePassword(e.target.value)}
                autoComplete="current-password"
                autoFocus
              />
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setRegenerateOpen(false); setRegeneratePassword(''); setRegenerateError(null) }}>
            Cancel
          </Button>
          <Button
            variant="contained"
            onClick={() => { setRegenerateError(null); runGatedAction({ purpose: 'regenerate_backup_codes', password: regeneratePassword }) }}
            disabled={(hasPassword && !regeneratePassword) || regenerateMutation.isPending}
          >
            Continue
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={revealedCodes.length > 0} maxWidth="sm" fullWidth>
        <DialogTitle>Save your backup codes</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Alert severity="warning">
              {revealedCodesSource === 'regenerated'
                ? 'These replace every backup code you had before — the old ones no longer work. '
                : 'Your passkey is registered. '}
              Save these backup codes in a safe place — they are shown only once. Each code can only
              be used once. If you lose access to every second factor and all backup codes, only an
              administrator can remove your 2FA enrollment.
            </Alert>
            <Paper variant="outlined" sx={{ p: 2 }}>
              <Stack spacing={0.5}>
                {revealedCodes.map((code) => (
                  <Typography key={code} component="code" sx={{ fontFamily: 'monospace' }}>
                    {code}
                  </Typography>
                ))}
              </Stack>
            </Paper>
            <Button variant="outlined" size="small" onClick={() => copyCodes(revealedCodes)}>
              Copy all codes
            </Button>
            {renderCopyOutcome(revealedCodes)}
            <FormControlLabel
              control={
                <Checkbox
                  checked={revealedCodesAcknowledged}
                  onChange={(e) => setRevealedCodesAcknowledged(e.target.checked)}
                />
              }
              label="I have saved these backup codes in a secure location"
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button
            variant="contained"
            disabled={!revealedCodesAcknowledged}
            onClick={() => { setRevealedCodes([]); setRevealedCodesAcknowledged(false); setCopyOutcome(null) }}
          >
            Done
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={waRevokeOpen !== null} onClose={() => setWaRevokeOpen(null)} maxWidth="sm" fullWidth>
        <DialogTitle>Revoke security key</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography>Revoke {waRevokeOpen?.name ?? 'this security key'}?</Typography>
            <Typography>{STEP_UP_ANNOUNCEMENT}</Typography>
            {waRevokeError && <Alert severity="error">{waRevokeError}</Alert>}
            {hasPassword && (
              <TextField
                label="Current password"
                type="password"
                value={waRevokePassword}
                onChange={(e) => setWaRevokePassword(e.target.value)}
                autoFocus
              />
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setWaRevokeOpen(null); setWaRevokePassword('') }}>
            Cancel
          </Button>
          <Button
            variant="contained"
            color="error"
            onClick={() => {
              if (waRevokeOpen) {
                setWaRevokeError(null)
                runGatedAction({
                  purpose: 'revoke_credential',
                  password: waRevokePassword,
                  credentialId: waRevokeOpen.id,
                })
              }
            }}
            disabled={waRevokeMutation.isPending || (hasPassword && waRevokePassword.length === 0)}
          >
            {waRevokeMutation.isPending ? 'Revoking…' : 'Revoke'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={waRenameOpen !== null} onClose={() => setWaRenameOpen(null)} maxWidth="sm" fullWidth>
        <DialogTitle>Rename security key</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <TextField
              label="Friendly name"
              value={waRenameValue}
              onChange={(e) => setWaRenameValue(e.target.value)}
              slotProps={{ htmlInput: { maxLength: 100 } }}
              autoFocus
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setWaRenameOpen(null)}>Cancel</Button>
          <Button
            variant="contained"
            onClick={() => waRenameOpen && waRenameMutation.mutate({ id: waRenameOpen.id, friendlyName: waRenameValue })}
            disabled={waRenameMutation.isPending || waRenameValue.trim().length === 0}
          >
            Save
          </Button>
        </DialogActions>
      </Dialog>

      {pendingStepUp !== null && (
        <StepUpDialog
          open
          purpose={pendingStepUp.purpose}
          resumeContext={safeStepUpContext(pendingStepUp)}
          notice={stepUpContextMismatch
            ? 'That confirmation was for a different action and cannot be reused here. Confirm this action separately.'
            : undefined}
          onConfirmed={handleStepUpConfirmed}
          onCancel={() => setPendingStepUp(null)}
        />
      )}
    </Box>
  )
}
