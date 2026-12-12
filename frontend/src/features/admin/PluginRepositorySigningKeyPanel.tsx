import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import type { PluginRepository, SetPluginRepositorySigningKeyRequest } from '../../contracts/generated/plugins'
import { pluginSigningKeyState } from '../../contracts/pluginRepositoryContracts'
import { featureKeys } from '../../contracts/featureKeys'
import { useIsCapabilityOn, useIsFeatureManaged } from '../auth/authStore'
import { CapabilitySwitchedOffNotice } from '../../components/CapabilitySwitchedOffNotice'
import { SIGNING_KEY_STATE_LABELS, validateSigningKey } from './pluginSigningKey'

type SigningKeyState = ReturnType<typeof pluginSigningKeyState>

function signingKeyChipColor(state: SigningKeyState, trustedGlobally: boolean): 'success' | 'error' | 'info' | 'default' {
  if (state === 'Pinned' || (state === 'Proposed' && trustedGlobally)) return 'success'
  if (state === 'RotationProposed') return 'error'
  if (state === 'Proposed') return 'info'
  return 'default'
}

function signingKeyExplainer(state: SigningKeyState, trustedGlobally: boolean, activeTrustedKeys: number): string | null {
  if (state === 'NotConfigured' && activeTrustedKeys === 0) {
    return 'No key is set and your trusted list is empty, so releases from this repository cannot be verified and install as Unsigned even when the publisher signed them.'
  }
  if (state === 'NotConfigured' && activeTrustedKeys > 0) {
    return `This repository has no key of its own, so releases are verified against the ${activeTrustedKeys} trusted publisher ${activeTrustedKeys === 1 ? 'key' : 'keys'} whose signer label matches the release. If none matches, a release installs as Unsigned; a signature that none of them verifies is recorded as VerificationFailed.`
  }
  if (state === 'Proposed' && !trustedGlobally) {
    return 'The index that lists this plugin advertises a publisher key. It is a candidate only — the same index also supplies the artifact digest, so accepting it means you trust that index for both. Compare the fingerprint against the publisher’s own channel before trusting it.'
  }
  if (state === 'Proposed') {
    return 'You trust this publisher key. It verifies releases in every repository that has no key of its own, including ones added later — you will not be asked again for the next plugin from this publisher.'
  }
  if (state === 'Pinned') {
    return 'Releases from this repository are verified against the key below, and ONLY against it — while a key is pinned here your trusted list is not consulted for this repository. A signature that fails to verify is recorded as VerificationFailed and raises a critical anomaly on the next update.'
  }
  if (state === 'RotationProposed') {
    return 'The index that lists this plugin now advertises a DIFFERENT key from the one pinned here. Nothing has been changed automatically, and because a pinned key excludes the trusted list, this repository will not follow the rotation until you act.'
  }
  return null
}

function renderPinnedKey(state: SigningKeyState, repo: PluginRepository) {
  if (state !== 'Pinned' && state !== 'RotationProposed') return null
  if (!repo.publicKeyFingerprint) {
    return (
    <Alert severity="warning" sx={{ mb: 2 }} data-testid="pinned-key-unusable">
      The pinned key is not an ML-DSA-65 key and verifies nothing, so releases from this repository are refused
      as VerificationFailed. Replace it with the publisher’s ML-DSA-65 key.
    </Alert>
    )
  }
  return (
    <Box sx={{ mb: 2 }}>
      <Typography variant="caption" color="textSecondary">
        Key in force{repo.signedByIdentifier ? ` — signed by “${repo.signedByIdentifier}”` : ''}
      </Typography>
      <Typography
        variant="body2"
        sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}
        data-testid="pinned-fingerprint"
      >
        {repo.publicKeyFingerprint}
      </Typography>
    </Box>
  )
}

function renderProposedKey({ repo, managed, canManage, trustedGlobally, busy, onAccept }: {
  repo: PluginRepository
  managed: boolean
  canManage: boolean
  trustedGlobally: boolean
  busy: boolean
  onAccept: () => void
}) {
  return (
      <Box sx={{ mb: 2 }}>
        <Typography variant="caption" color="textSecondary">
          {trustedGlobally ? 'Trusted' : 'Proposed'}
          {repo.proposedSignedByIdentifier ? ` — signed by “${repo.proposedSignedByIdentifier}”` : ''}
        </Typography>
        <Typography
          variant="body2"
          sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}
          data-testid="proposed-fingerprint"
        >
          {repo.proposedPublicKeyFingerprint}
        </Typography>
        {managed && !trustedGlobally && (
          <Typography variant="caption" color="textSecondary" component="div" sx={{ mt: 0.5 }}>
            The trusted publisher keys are managed by the deployment configuration, so this key
            cannot be added here. Declare it there to trust it.
          </Typography>
        )}
        {canManage && !managed && !trustedGlobally && (
          <>
            <Button
              size="small"
              variant="contained"
              sx={{ mt: 1 }}
              disabled={busy}
              onClick={onAccept}
            >
              Trust this key
            </Button>
            <Typography variant="caption" color="textSecondary" component="div" sx={{ mt: 0.5 }}>
              Adds the key to your trusted publisher list. It will verify releases in every
              repository signed with it, including ones added later.
            </Typography>
          </>
        )}
        {trustedGlobally && (
          <Typography variant="caption" color="textSecondary" component="div" sx={{ mt: 0.5 }}>
            In your trusted publisher list. Manage it under Settings → Trusted publisher keys.
          </Typography>
        )}
      </Box>
  )
}

function renderRotationAlert({ repo, canManage, disabled, onReplace }: {
  repo: PluginRepository
  canManage: boolean
  disabled: boolean
  onReplace: () => void
}) {
  return (
      <Alert severity="error" sx={{ mb: 2 }} data-testid="signing-key-rotation-alert" role="alert">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>Publisher key rotation proposed</Typography>
        <Typography variant="caption" component="div" sx={{ mt: 1 }}>In force</Typography>
        <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
          {repo.publicKeyFingerprint}
        </Typography>
        <Typography variant="caption" component="div" sx={{ mt: 1 }}>
          Proposed by the index{repo.proposedSignedByIdentifier ? ` — “${repo.proposedSignedByIdentifier}”` : ''}
        </Typography>
        <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
          {repo.proposedPublicKeyFingerprint}
        </Typography>
        <Typography variant="caption" component="div" sx={{ mt: 1 }}>
          A legitimate rotation and a compromised index look identical from here. Confirm the new
          fingerprint through the publisher&rsquo;s own channel before replacing the key.
        </Typography>
        {canManage && (
          <Button
            size="small"
            color="error"
            variant="contained"
            sx={{ mt: 1 }}
            disabled={disabled}
            onClick={onReplace}
          >
            Replace pinned key
          </Button>
        )}
      </Alert>
  )
}

function renderOverrideForm(props: {
  repo: PluginRepository
  customRepositoriesOn: boolean
  keyWriteBlocked: boolean
  activeTrustedKeys: number
  manualKey: string
  manualSignedBy: string
  validationError: string | null
  error: Error | null
  onManualKeyChange: (value: string) => void
  onSignedByChange: (value: string) => void
  onSave: () => void
  onClear: () => void
}) {
  const {
    repo,
    customRepositoriesOn,
    keyWriteBlocked,
    activeTrustedKeys,
    manualKey,
    manualSignedBy,
    validationError,
    error,
    onManualKeyChange,
    onSignedByChange,
    onSave,
    onClear,
  } = props
  return (
      <Stack spacing={1.5}>
        {!customRepositoriesOn && <CapabilitySwitchedOffNotice />}
        <Typography variant="caption" color="textSecondary" data-testid="repo-override-explainer">
          Repository override — for holding this one source to a specific key. While it is set, your
          trusted publisher list is ignored for this repository. Leave it empty to use the list.
        </Typography>
        <TextField
          label="Public key (base64, ML-DSA-65)"
          size="small"
          fullWidth
          value={manualKey}
          onChange={(e) => onManualKeyChange(e.target.value)}
          error={Boolean(validationError)}
          helperText={validationError ?? '2604 base64 characters (1952 bytes).'}
          slotProps={{ htmlInput: { spellCheck: false, autoCapitalize: 'none', 'aria-label': 'Public key (base64, ML-DSA-65)' } }}
        />
        <TextField
          label="Signed by (optional label)"
          size="small"
          fullWidth
          value={manualSignedBy}
          onChange={(e) => onSignedByChange(e.target.value)}
          helperText={'Must match the manifest’s signedBy when both are present, or verification is refused.'}
          slotProps={{ htmlInput: { 'aria-label': 'Signed by (optional label)' } }}
        />
        <Stack direction="row" spacing={1}>
          <Button variant="contained" size="small" onClick={onSave} disabled={keyWriteBlocked}>
            Save key
          </Button>
          {repo.publicKeyMlDsa65 && (
            <Button variant="outlined" size="small" color="error" onClick={onClear} disabled={keyWriteBlocked}>
              Clear key
            </Button>
          )}
        </Stack>
        {repo.publicKeyMlDsa65 && (
          <Typography variant="caption" color="textSecondary" data-testid="clear-key-warning">
            {activeTrustedKeys > 0
              ? 'Clearing the override hands this repository back to your trusted publisher list. If no trusted key signed a release, it is recorded as Unsigned again.'
              : 'Clearing the key means releases stop being verified: installed plugins are recorded as Unsigned again and the marketplace stops showing them as Signed.'}
          </Typography>
        )}
        {error && (
          <Alert severity="error" role="alert">
            {error.message}
          </Alert>
        )}
      </Stack>
  )
}

export function PluginRepositorySigningKeyPanel({
  repo,
  onChanged,
  canManage = true,
}: {
  repo: PluginRepository
  onChanged: () => void
  canManage?: boolean
}) {
  const managed = useIsFeatureManaged(featureKeys.trustedKeys)
  const customRepositoriesOn = useIsCapabilityOn('customRepositories')
  const state = pluginSigningKeyState(repo.signingKeyState)
  const [manualKey, setManualKey] = useState('')
  const [manualSignedBy, setManualSignedBy] = useState('')
  const [validationError, setValidationError] = useState<string | null>(null)

  const mutation = useMutation({
    mutationFn: (req: SetPluginRepositorySigningKeyRequest) =>
      apiClient.pluginRepositories.setSigningKey(repo.id, req),
    onSuccess: () => {
      setManualKey('')
      setManualSignedBy('')
      setValidationError(null)
      onChanged()
    },
  })

  const trustMutation = useMutation({
    mutationFn: () =>
      apiClient.pluginTrustedKeys.trust({
        publicKeyMlDsa65: repo.proposedPublicKeyMlDsa65 ?? '',
        signedByIdentifier: repo.proposedSignedByIdentifier ?? null,
      }),
    onSuccess: () => onChanged(),
  })

  const acceptProposal = () => trustMutation.mutate()

  const replacePinnedKey = () =>
    mutation.mutate({
      publicKeyMlDsa65: repo.proposedPublicKeyMlDsa65 ?? null,
      signedByIdentifier: repo.proposedSignedByIdentifier ?? null,
    })

  const busy = mutation.isPending || trustMutation.isPending
  const keyWriteBlocked = busy || !customRepositoriesOn
  const trustedGlobally = repo.proposedPublicKeyIsTrusted === true
  const activeTrustedKeys = repo.activeTrustedKeyCount ?? 0

  const saveManual = () => {
    const error = validateSigningKey(manualKey)
    setValidationError(error)
    if (error) return
    mutation.mutate({
      publicKeyMlDsa65: manualKey.trim(),
      signedByIdentifier: manualSignedBy.trim() === '' ? null : manualSignedBy.trim(),
    })
  }

  const clearKey = () => mutation.mutate({ publicKeyMlDsa65: null, signedByIdentifier: null })

  const chipColor = signingKeyChipColor(state, trustedGlobally)

  const chipLabel =
    state === 'Proposed' && trustedGlobally ? 'Trusted publisher key' : SIGNING_KEY_STATE_LABELS[state]

  return (
    <Paper sx={{ p: 2, mb: 2 }}>
      <Stack direction="row" sx={{ alignItems: 'center', gap: 1, mb: 1 }}>
        <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Signature verification</Typography>
        <Chip
          size="small"
          color={chipColor}
          label={chipLabel}
          data-testid="signing-key-state"
        />
      </Stack>

      <Typography variant="body2" color="textSecondary" data-testid="signing-key-explainer" sx={{ mb: 2 }}>
        {signingKeyExplainer(state, trustedGlobally, activeTrustedKeys)}
      </Typography>

      {renderPinnedKey(state, repo)}

      {state === 'Proposed' && renderProposedKey({
        repo,
        managed,
        canManage,
        trustedGlobally,
        busy,
        onAccept: acceptProposal,
      })}

      {state === 'RotationProposed' && renderRotationAlert({
        repo,
        canManage,
        disabled: keyWriteBlocked,
        onReplace: replacePinnedKey,
      })}

      {canManage && renderOverrideForm({
        repo,
        customRepositoriesOn,
        keyWriteBlocked,
        activeTrustedKeys,
        manualKey,
        manualSignedBy,
        validationError,
        error: mutation.isError || trustMutation.isError ? ((mutation.error ?? trustMutation.error) as Error) : null,
        onManualKeyChange: (value) => {
          setManualKey(value)
          setValidationError(null)
        },
        onSignedByChange: setManualSignedBy,
        onSave: saveManual,
        onClear: clearKey,
      })}
    </Paper>
  )
}
