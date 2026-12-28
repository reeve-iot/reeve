import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { featureKeys } from '../../contracts/featureKeys'
import { useCanViewIntegrations, useIsFeatureManaged, usePermissions } from '../auth/authStore'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { validateSigningKey } from './pluginSigningKey'
import { Timestamp } from '../../lib/Timestamp'

export function PluginTrustedKeysPage() {
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const canView = useCanViewIntegrations()
  const managed = useIsFeatureManaged(featureKeys.trustedKeys)
  const queryClient = useQueryClient()

  const [newKey, setNewKey] = useState('')
  const [newSignedBy, setNewSignedBy] = useState('')
  const [newNote, setNewNote] = useState('')
  const [validationError, setValidationError] = useState<string | null>(null)

  const keysQuery = useQuery({
    queryKey: queryKeys.pluginTrustedKeys,
    queryFn: ({ signal }) => apiClient.pluginTrustedKeys.list(signal),
    enabled: canView,
  })

  const invalidate = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTrustedKeys })
    void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
  }

  const wasManaged = useRef(managed)
  useEffect(() => {
    if (managed && !wasManaged.current) {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginTrustedKeys })
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
    }
    wasManaged.current = managed
  }, [managed, queryClient])

  const trustMutation = useMutation({
    mutationFn: () =>
      apiClient.pluginTrustedKeys.trust({
        publicKeyMlDsa65: newKey.trim(),
        signedByIdentifier: newSignedBy.trim() === '' ? null : newSignedBy.trim(),
        note: newNote.trim() === '' ? null : newNote.trim(),
      }),
    onSuccess: () => {
      setNewKey('')
      setNewSignedBy('')
      setNewNote('')
      setValidationError(null)
      invalidate()
    },
  })

  const revokeMutation = useMutation({
    mutationFn: (id: string) => apiClient.pluginTrustedKeys.revoke(id),
    onSuccess: invalidate,
  })

  const addKey = () => {
    const error = validateSigningKey(newKey)
    setValidationError(error)
    if (error) return
    trustMutation.mutate()
  }

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Trusted key management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role includes neither the integrations.view nor the integrations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  const keys = keysQuery.data ?? []
  const activeCount = keys.filter((k) => k.isActive).length

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />

      <Paper sx={{ p: 2, mb: 3 }} variant="outlined">
        <Typography variant="subtitle1" sx={{ fontWeight: 600, mb: 1 }}>Trusted publisher keys</Typography>
        <Typography variant="body2" color="textSecondary">
          A key listed here verifies plugin releases in <strong>every</strong> repository that has no
          key of its own, including repositories added later. That is what lets you trust a publisher
          once instead of repeating the decision per plugin — but it means you are trusting the
          keyholder rather than a particular source. Compare a fingerprint against the publisher’s own
          channel before adding it; a key offered by an index arrives through the same channel as the
          artifact, so it proves consistency, not authenticity.
        </Typography>
      </Paper>

      <Box role="status" aria-live="polite" sx={managed ? { mb: 3 } : undefined}>
        {managed ? <ManagedFeatureNotice /> : null}
      </Box>

      {managed || !canManage ? null : (
      <Paper sx={{ p: 2, mb: 3 }}>
        <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 1.5 }}>Trust a key</Typography>
        <Stack spacing={1.5}>
          <TextField
            label="Public key (base64, ML-DSA-65)"
            size="small"
            fullWidth
            value={newKey}
            onChange={(e) => { setNewKey(e.target.value); setValidationError(null) }}
            error={Boolean(validationError)}
            helperText={validationError ?? '2604 base64 characters (1952 bytes).'}
            slotProps={{ htmlInput: { spellCheck: false, autoCapitalize: 'none', 'aria-label': 'Public key (base64, ML-DSA-65)' } }}
          />
          <TextField
            label="Signed by (optional label)"
            size="small"
            fullWidth
            value={newSignedBy}
            onChange={(e) => setNewSignedBy(e.target.value)}
            helperText={'Must match the manifest’s signedBy when both are present, or verification is refused.'}
            slotProps={{ htmlInput: { 'aria-label': 'Signed by (optional label)' } }}
          />
          <TextField
            label="Note (optional)"
            size="small"
            fullWidth
            value={newNote}
            onChange={(e) => setNewNote(e.target.value)}
            helperText="Where you confirmed the fingerprint — the thing your future self will want to know."
            slotProps={{ htmlInput: { 'aria-label': 'Note (optional)' } }}
          />
          <Box>
            <Button variant="contained" size="small" onClick={addKey} disabled={trustMutation.isPending}>
              Trust key
            </Button>
          </Box>
          {trustMutation.isError && (
            <Alert severity="error" role="alert">{(trustMutation.error as Error).message}</Alert>
          )}
        </Stack>
      </Paper>
      )}

      {keysQuery.isLoading && (
        <Box sx={{ display: 'flex', justifyContent: 'center' }}><CircularProgress /></Box>
      )}

      {keysQuery.error && (
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Trusted keys are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{keysQuery.error.message}</Typography>
        </Alert>
      )}

      {!keysQuery.isLoading && !keysQuery.error && keys.length === 0 && (
        <Alert severity="info" data-testid="trusted-keys-empty">
          No publisher keys are trusted, so plugin releases can only be verified by a key pinned on an
          individual repository. Signed plugins install as Unsigned until a key is available.
        </Alert>
      )}

      {keys.length > 0 && (
        <>
          <Typography variant="caption" color="textSecondary" data-testid="trusted-keys-count">
            {activeCount} active of {keys.length} recorded
          </Typography>
          <TableContainer component={Paper} sx={{ mt: 1 }}>
            <Table size="small">
              <TableHead>
                <TableRow>
                  <TableCell>Fingerprint</TableCell>
                  <TableCell>Signed by</TableCell>
                  <TableCell>Trusted</TableCell>
                  <TableCell>Note</TableCell>
                  <TableCell>Status</TableCell>
                  <TableCell align="right">Actions</TableCell>
                </TableRow>
              </TableHead>
              <TableBody>
                {keys.map((key) => {
                  const declared = key.source === 'config'
                  return (
                  <TableRow key={key.id} data-testid={`trusted-key-${key.id}`}>
                    <TableCell sx={{ fontFamily: 'monospace', wordBreak: 'break-all', maxWidth: 320 }}>
                      {key.publicKeyFingerprint ?? key.publicKeyMlDsa65}
                    </TableCell>
                    <TableCell>{key.signedByIdentifier ?? '—'}</TableCell>
                    <TableCell>
                      {declared || !key.trustedAtUtc ? (
                        '—'
                      ) : (
                        <>
                          <Typography variant="body2"><Timestamp value={key.trustedAtUtc} /></Typography>
                          <Typography variant="caption" color="textSecondary">
                            {key.source === 'builtin' ? 'Shipped with Reeve' : `by ${key.trustedByUserId}`}
                          </Typography>
                        </>
                      )}
                    </TableCell>
                    <TableCell>{key.note ?? '—'}</TableCell>
                    <TableCell>
                      <Chip
                        size="small"
                        color={key.isActive ? 'success' : 'default'}
                        label={key.isActive ? 'Trusted' : 'Revoked'}
                      />
                    </TableCell>
                    <TableCell align="right">
                      {declared ? (
                        <Chip size="small" variant="outlined" label="Declared by the deployment" />
                      ) : (
                        key.isActive && !managed && canManage && (
                          <Button
                            size="small"
                            color="error"
                            onClick={() => revokeMutation.mutate(key.id)}
                            disabled={revokeMutation.isPending}
                          >
                            Revoke
                          </Button>
                        )
                      )}
                    </TableCell>
                  </TableRow>
                  )
                })}
              </TableBody>
            </Table>
          </TableContainer>
          {managed ? (
            <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
              A key listed as revoked is refused as a stored installation key. A key removed from the
              deployment&rsquo;s trusted list is simply no longer trusted and is not listed here.
            </Typography>
          ) : (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
            Revoked keys stay listed on purpose: the record of who admitted a key has to outlive the
            trust itself. Revoking re-verifies every installed plugin, so anything that only verified
            through that key is recorded as Unsigned again.
          </Typography>
          )}
          {revokeMutation.isError && (
            <Alert severity="error" role="alert" sx={{ mt: 1 }}>
              {(revokeMutation.error as Error).message}
            </Alert>
          )}
        </>
      )}
    </Box>
  )
}
