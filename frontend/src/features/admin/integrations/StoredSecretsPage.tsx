import { queryKeys } from '../../../lib/queryKeys'
import { useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { SecretField } from '../../secrets/SecretField'
import { StepUpDialog } from '../../auth/StepUpDialog'
import {
  storedSecretLocationSchema,
  type StoredSecretInventoryItem,
  type StoredSecretLocation,
} from '../../../contracts/secretProviderContracts'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import { useReturnedStepUpProof } from '../../auth/useReturnedStepUpProof'

const OUTCOME_TEXT: Record<string, string> = {
  match: 'The value matched and the reference was bound.',
  mismatch: 'The provider value does not match the stored value. Nothing changed.',
  unresolved: 'The provider reference could not be resolved. Nothing changed.',
  policyRefused: 'This field or provider reference is not allowed for secret binding. Nothing changed.',
  unreadable: 'This stored value cannot be decrypted. Nothing changed.',
  notStoredValue: 'This field has no readable stored value. Nothing changed.',
  alreadyReference: 'This field already contains a provider reference.',
  concurrentChange: 'The stored value changed during this operation. Nothing changed.',
  activeUpdate: 'A workload update is in progress. Try again when it finishes.',
  validationRefused: 'The workload cannot accept this reference in its current state. Nothing changed.',
  hostRefused: 'The host could not validate this workload. Nothing changed.',
  unsupported: 'Moving this field to a provider is not available yet.',
}

function locationOf(item: StoredSecretInventoryItem): StoredSecretLocation {
  return item.location
}

function sameLocation(left: StoredSecretLocation, right: StoredSecretLocation): boolean {
  if (left.kind !== right.kind) return false
  return left.kind === 'plugin' && right.kind === 'plugin'
    ? left.instanceId === right.instanceId && left.fieldName === right.fieldName
    : left.kind === 'workload' && right.kind === 'workload'
      && left.workloadId === right.workloadId
      && left.groupName === right.groupName
      && left.parameterName === right.parameterName
}

export function StoredSecretsPage() {
  const queryClient = useQueryClient()
  const revealOn = useIsCapabilityOn('secretReveal')
  const inventory = useQuery({ queryKey: queryKeys.secretStoredValues, queryFn: ({ signal }) => apiClient.secrets.storedValues(signal) })
  const [moving, setMoving] = useState<StoredSecretInventoryItem | null>(null)
  const [reference, setReference] = useState('')
  const [revealing, setRevealing] = useState<StoredSecretLocation | null>(null)
  const [revealedValue, setRevealedValue] = useState<string | null>(null)
  const [stepUpOpen, setStepUpOpen] = useState(false)
  const [result, setResult] = useState<string | null>(null)
  const [revealError, setRevealError] = useState<string | null>(null)
  const [revealPending, setRevealPending] = useState(false)
  const [returnedRevealUsed, setReturnedRevealUsed] = useState(false)
  const returnedStepUp = useReturnedStepUpProof('reveal_secret', returnedRevealUsed)
  const activeReveal = useRef<string | null>(null)

  const bindMutation = useMutation({
    mutationFn: ({ item, ref }: { item: StoredSecretInventoryItem; ref: string }) => apiClient.secrets.bindStoredValue(locationOf(item), ref),
    onSuccess: async (response) => {
      setResult(OUTCOME_TEXT[response.outcome] ?? 'The operation could not be completed.')
      setMoving(null)
      setReference('')
      await queryClient.invalidateQueries({ queryKey: queryKeys.secretStoredValues })
    },
    onError: (error: unknown) => {
      const data = error instanceof ApiError && error.data && typeof error.data === 'object'
        ? error.data as { outcome?: unknown }
        : undefined
      const outcome = typeof data?.outcome === 'string' ? data.outcome : undefined
      if (outcome && OUTCOME_TEXT[outcome]) {
        setResult(OUTCOME_TEXT[outcome])
        setMoving(null)
        setReference('')
      }
    },
  })
  function dismissReveal() {
    activeReveal.current = null
    setRevealing(null)
    setRevealedValue(null)
    setRevealPending(false)
  }

  function displayName(item: StoredSecretInventoryItem) {
    return item.location.kind === 'plugin' ? item.pluginTypeId ?? item.ownerName : item.workloadId ?? item.ownerName
  }

  function locationLabel(item: StoredSecretInventoryItem) {
    return item.location.kind === 'plugin'
      ? `Plugin instance · ${item.instanceName}`
      : `Workload instance · ${item.instanceName}`
  }

  function fieldLabel(item: StoredSecretInventoryItem) {
    return item.location.kind === 'plugin'
      ? item.location.fieldName
      : `${item.location.groupName} / ${item.location.parameterName}`
  }

  function revealWithProof(location: StoredSecretLocation, token: string) {
    const identity = JSON.stringify(location)
    activeReveal.current = identity
    setRevealing(location)
    setRevealPending(true)
    void apiClient.secrets.revealStoredValue(location, token)
      .then((response) => { if (activeReveal.current === identity) setRevealedValue(response.value) })
      .catch((error: unknown) => {
        if (activeReveal.current !== identity) return
        const data = error instanceof ApiError && error.data && typeof error.data === 'object'
          ? error.data as { outcome?: unknown }
          : undefined
        setRevealError(data?.outcome === 'unreadable'
          ? 'This stored value cannot be decrypted and was not revealed.'
          : 'The secret could not be revealed. Try again.')
      })
      .finally(() => { if (activeReveal.current === identity) setRevealPending(false) })
  }

  return <Box sx={{ p: 3, maxWidth: 1100, mx: 'auto' }}>
    <Stack spacing={2}>
      <Typography variant="body2" color="textSecondary">
        Move stored values to a secret provider. The inventory shows locations only; values are never included.
      </Typography>
      {revealOn ? null : <CapabilitySwitchedOffNotice />}
      {result && <Alert onClose={() => setResult(null)} severity="info">{result}</Alert>}
      {revealError && <Alert severity="error" onClose={() => setRevealError(null)}>{revealError}</Alert>}
      {returnedStepUp.kind === 'proof' && (() => {
        const parsed = storedSecretLocationSchema.safeParse(returnedStepUp.proof.resumeContext)
        if (!parsed.success) return <Alert severity="error">The saved reveal request was invalid and was discarded.</Alert>
        const item = inventory.data?.find((candidate) => sameLocation(candidate.location, parsed.data))
        const secretName = item ? `${fieldLabel(item)} (${locationLabel(item)})` : 'the requested secret'
        return <Alert severity="success" action={<Button color="inherit" size="small" disabled={returnedRevealUsed || !revealOn} onClick={() => {
          setReturnedRevealUsed(true)
          revealWithProof(parsed.data, returnedStepUp.proof.token)
        }}>Reveal now</Button>}>Identity confirmed. Reveal {secretName} once when ready.</Alert>
      })()}
      {returnedStepUp.kind === 'expired' && <Alert severity="warning">That confirmation expired. Start the reveal again.</Alert>}
      {returnedStepUp.kind === 'mismatch' && <Alert severity="error">That confirmation did not match this reveal and was discarded.</Alert>}
      {inventory.isError && <Alert severity="error">Stored secrets could not be loaded. Try again.</Alert>}
      {inventory.isLoading ? <Typography>Loading stored secrets…</Typography> : inventory.data?.length === 0 ?
        <Alert severity="success">No stored secret values need moving.</Alert> : inventory.data && <Paper variant="outlined"><Table size="small">
          <TableHead><TableRow><TableCell>Location</TableCell><TableCell>Owner</TableCell><TableCell>Field</TableCell><TableCell align="right">Actions</TableCell></TableRow></TableHead>
          <TableBody>{inventory.data.map((item) => <TableRow key={JSON.stringify(item.location)}>
            <TableCell>{locationLabel(item)}</TableCell>
            <TableCell>{displayName(item)}</TableCell>
            <TableCell>{fieldLabel(item)}{item.status === 'unreadable' && <Typography variant="caption" sx={{ display: 'block' }} color="errorText">Stored value is unreadable</Typography>}</TableCell>
            <TableCell align="right"><Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}>
              <Button size="small" disabled={!revealOn || item.status === 'unreadable'} title={revealOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE} onClick={() => { activeReveal.current = JSON.stringify(item.location); setRevealedValue(null); setRevealPending(false); setRevealing(item.location); setRevealError(null); setStepUpOpen(true) }}>Reveal once</Button>
              <Button size="small" disabled={item.status !== 'stored_value'} onClick={() => { setMoving(item); setReference(''); setResult(null) }}>Move to provider</Button>
            </Stack></TableCell>
          </TableRow>)}</TableBody>
        </Table></Paper>}
    </Stack>

    <Dialog open={moving !== null} onClose={() => setMoving(null)} fullWidth maxWidth="sm">
      <DialogTitle>Move to provider</DialogTitle>
      <DialogContent><Stack spacing={2} sx={{ pt: 1 }}>
        <Typography>Choose a reference for {moving ? fieldLabel(moving) : 'this field'}. Reeve checks that its resolved value matches before replacing the stored value.</Typography>
        <SecretField label="Secret reference" value={reference} onChange={setReference} providerMode />
        {bindMutation.isError && <Alert severity="error">The reference could not be bound. The stored value was not changed.</Alert>}
      </Stack></DialogContent>
      <DialogActions>
        <Button onClick={() => setMoving(null)}>Cancel</Button>
        <Button disabled={!moving || !reference.startsWith('ref:') || bindMutation.isPending} onClick={() => moving && bindMutation.mutate({ item: moving, ref: reference })}>
          {bindMutation.isPending ? 'Checking…' : 'Check and move'}
        </Button>
      </DialogActions>
    </Dialog>

    <StepUpDialog open={stepUpOpen} purpose="reveal_secret" resumeContext={revealing ?? undefined} onCancel={() => { setStepUpOpen(false); setRevealing(null) }} onConfirmed={(token) => {
      setStepUpOpen(false)
      const location = revealing
      if (location) {
        revealWithProof(location, token)
      }
    }} />
    <Dialog open={revealing !== null && (revealedValue !== null || revealPending)} onClose={dismissReveal} fullWidth maxWidth="sm">
      <DialogTitle>Revealed once</DialogTitle>
      <DialogContent><Stack spacing={1} sx={{ pt: 1 }}>
        {revealPending ? <Typography>Retrieving stored value…</Typography> : <>
          <Typography>This value is shown only in this view. Copy it now if needed; closing this dialog clears it.</Typography>
          <TextField label="Stored value" value={revealedValue ?? ''} multiline minRows={2} fullWidth slotProps={{ input: { readOnly: true } }} />
        </>}
      </Stack></DialogContent>
      <DialogActions><Button onClick={dismissReveal}>Dismiss</Button></DialogActions>
    </Dialog>
  </Box>
}
