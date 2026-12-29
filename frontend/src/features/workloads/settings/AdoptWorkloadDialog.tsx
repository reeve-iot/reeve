import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import { workloadQueryKeys } from '../queryKeys'
import {
  adoptionClassName,
  adoptionOutcomeName,
  type AdoptionCandidate,
  type AdoptionResult,
} from '../../../contracts/workloadContracts'

const CLASS_LABELS: Record<string, string> = {
  ForeignInstallation: 'Another installation',
  ManualManaged: 'Manual → managed',
}

function classLabel(value: number | string): string {
  const name = adoptionClassName(value)
  return CLASS_LABELS[name] ?? name
}

function isFromAnotherInstallation(candidate: AdoptionCandidate): boolean {
  return adoptionClassName(candidate.class) === 'ForeignInstallation'
}

export function AdoptWorkloadDialog({
  open,
  onClose,
  canApprove,
}: {
  open: boolean
  onClose: () => void
  canApprove: boolean
}) {
  const queryClient = useQueryClient()
  const [selected, setSelected] = useState<AdoptionCandidate | null>(null)

  const detectQuery = useQuery({
    queryKey: workloadQueryKeys.adoption,
    queryFn: ({ signal }) => apiClient.workloads.adoption.detect(signal),
    enabled: open,
  })

  const candidates = useMemo(() => detectQuery.data ?? [], [detectQuery.data])

  function handleClose() {
    setSelected(null)
    onClose()
  }

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="md" fullWidth data-testid="adopt-workload-dialog">
      <DialogTitle>Adopt a workload</DialogTitle>
      <DialogContent dividers>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Adoption takes over cluster resources that carry a Reeve instance label but that this installation does
          not manage: what another installation left behind, for example after the database was replaced, or a
          workload you deployed yourself. Ownership evidence is verified before anything changes. A matching name
          is never enough.
        </Typography>

        {detectQuery.isLoading && (
          <Typography variant="body2" color="textSecondary">
            Detecting adoptable workloads…
          </Typography>
        )}

        {detectQuery.isError && (
          <Alert severity="error" role="alert">
            {(detectQuery.error as Error).message}
          </Alert>
        )}

        {detectQuery.isSuccess && candidates.length === 0 && !selected && (
          <Typography variant="body2" color="textSecondary" data-testid="adopt-no-candidates">
            No adoptable workloads were detected. (Detection needs a reachable Kubernetes provider — it is
            never offered blind.)
          </Typography>
        )}

        {candidates.length > 0 && !selected && (
          <Stack spacing={1} data-testid="adopt-candidate-list">
            <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
              Detected candidates
            </Typography>
            {candidates.map((c) => (
              <CandidateRow key={c.instanceLabel} candidate={c} onChoose={() => setSelected(c)} />
            ))}
          </Stack>
        )}

        {selected && (
          <AdoptEvidenceForm
            candidate={selected}
            canApprove={canApprove}
            onBack={() => setSelected(null)}
            onSettled={() => void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })}
          />
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose}>Close</Button>
      </DialogActions>
    </Dialog>
  )
}

function CandidateRow({ candidate, onChoose }: { candidate: AdoptionCandidate; onChoose: () => void }) {
  return (
    <Box
      sx={{ p: 1.5, border: 1, borderColor: 'divider', borderRadius: 1 }}
      data-testid={`adopt-candidate-${candidate.instanceLabel}`}
    >
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 0.5, mb: 0.5 }}>
        <Typography variant="body2" sx={{ fontFamily: 'monospace', fontWeight: 600 }}>
          {candidate.instanceLabel}
        </Typography>
        <Chip size="small" variant="outlined" label={classLabel(candidate.class)} />
        <Chip size="small" variant="outlined" label={`${candidate.resources.length} resource(s)`} />
      </Stack>
      <Button size="small" variant="outlined" onClick={onChoose} data-testid={`adopt-choose-${candidate.instanceLabel}`}>
        Review &amp; adopt
      </Button>
    </Box>
  )
}

function defaultEvidence(candidate: AdoptionCandidate): {
  expectedImage: string
  expectedPvcNames: string
} {
  const firstImage = candidate.resources.find((r) => r.image)?.image ?? ''
  const pvcNames = candidate.resources
    .filter((r) => r.isPersistentVolumeClaim)
    .map((r) => r.name)
  return { expectedImage: firstImage, expectedPvcNames: pvcNames.join('\n') }
}

function AdoptEvidenceForm({
  candidate,
  canApprove,
  onBack,
  onSettled,
}: {
  candidate: AdoptionCandidate
  canApprove: boolean
  onBack: () => void
  onSettled: () => void
}) {
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const defaults = useMemo(() => defaultEvidence(candidate), [candidate])
  const [expectedImage, setExpectedImage] = useState(defaults.expectedImage)
  const [expectedPvcNames, setExpectedPvcNames] = useState(defaults.expectedPvcNames)

  const adoptMutation = useMutation<AdoptionResult, unknown>({
    mutationFn: () =>
      apiClient.workloads.adoption.adopt(candidate.instanceLabel, {
        expectedLabels: { 'reeve-iot.dev/workload-instance': candidate.instanceLabel },
        expectedImage: expectedImage.trim() ? expectedImage.trim() : undefined,
        expectedPvcNames: expectedPvcNames
          .split('\n')
          .map((s) => s.trim())
          .filter(Boolean),
      }),
    onSettled,
  })

  const hasVolumes = candidate.resources.some((r) => r.isPersistentVolumeClaim)
  const evidenceFailures = extractEvidenceFailures(adoptMutation.error)
  const retryableMessage = extractRetryableMessage(adoptMutation.error)
  const adoptedResult =
    adoptMutation.data && adoptionOutcomeName(adoptMutation.data.outcome) === 'Adopted'
      ? adoptMutation.data
      : null

  return (
    <Box data-testid="adopt-evidence-form">
      <Button size="small" onClick={onBack} sx={{ mb: 1 }}>
        ← Back to candidates
      </Button>

      <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
        {candidate.instanceLabel} — {classLabel(candidate.class)}
      </Typography>

      <Typography variant="body2" sx={{ fontWeight: 600, mt: 1.5, mb: 0.5 }}>
        Detected resources
      </Typography>
      <Stack spacing={0.5} data-testid="adopt-detected-resources">
        {candidate.resources.map((r, i) => (
          <Typography key={`${r.name}-${i}`} variant="caption" sx={{ fontFamily: 'monospace' }}>
            {r.name}
            {r.image ? ` — ${r.image}` : ''}
            {r.isPersistentVolumeClaim ? ' (PVC)' : ''}
          </Typography>
        ))}
      </Stack>

      {isFromAnotherInstallation(candidate) && !adoptedResult && (
        <Alert severity="warning" sx={{ mt: 2 }} data-testid="adopt-foreign-notice">
          Adopt it only if that installation is gone: a running one deploys the workload again.{' '}
          {hasVolumes
            ? 'Adopting removes this workload from the cluster and keeps its volumes. To use the data, install the same plugin afterwards and choose Restore previous data for each volume. A Reeve application, such as the Matter bridge, offers no restore: copy its data instead of adopting it.'
            : 'Adopting removes this workload from the cluster. It has no volumes to keep.'}
        </Alert>
      )}

      <Divider sx={{ my: 2 }} />

      <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>
        Ownership evidence
      </Typography>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1.5 }}>
        The instance label <code>{candidate.instanceLabel}</code> is always verified. Assert the image and/or
        PVC names the candidate must match — weaker evidence verifies against less; a mismatch is refused.
      </Typography>
      <Stack spacing={1.5}>
        <TextField
          label="Expected image"
          size="small"
          fullWidth
          value={expectedImage}
          onChange={(e) => setExpectedImage(e.target.value)}
          helperText="The container image the workload object must run (leave blank to skip image evidence)."
          data-testid="adopt-expected-image"
        />
        <TextField
          label="Expected PVC names (one per line)"
          size="small"
          fullWidth
          multiline
          minRows={2}
          value={expectedPvcNames}
          onChange={(e) => setExpectedPvcNames(e.target.value)}
          helperText="The PVC names the candidate must bind (leave blank to skip PVC evidence)."
          data-testid="adopt-expected-pvcs"
        />
      </Stack>

      {evidenceFailures && (
        <Alert severity="warning" role="alert" sx={{ mt: 2 }} data-testid="adopt-evidence-failures">
          <Typography variant="body2" sx={{ fontWeight: 600, mb: 0.5 }}>
            Evidence did not verify — nothing was adopted.
          </Typography>
          <Box component="ul" sx={{ pl: 3, m: 0 }}>
            {evidenceFailures.map((f, i) => (
              <li key={i}>
                <Typography variant="body2">{f}</Typography>
              </li>
            ))}
          </Box>
        </Alert>
      )}

      {retryableMessage && (
        <Alert severity="error" role="alert" sx={{ mt: 2 }} data-testid="adopt-retryable-error">
          {retryableMessage} Go back to the candidates before you try again.
        </Alert>
      )}

      {adoptedResult && (
        <Alert severity="success" role="alert" sx={{ mt: 2 }} data-testid="adopt-success">
          <AdoptedSummary result={adoptedResult} fromAnotherInstallation={isFromAnotherInstallation(candidate)} />
        </Alert>
      )}

      {!privilegedInstallOn && <CapabilitySwitchedOffNotice sx={{ mt: 2 }} />}

      <Box sx={{ mt: 2 }}>
        <Button
          variant="contained"
          color="warning"
          disabled={!canApprove || !privilegedInstallOn || adoptMutation.isPending || adoptedResult !== null || retryableMessage !== null}
          title={privilegedInstallOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          onClick={() => adoptMutation.mutate()}
          data-testid="adopt-confirm"
        >
          {adoptMutation.isPending ? 'Adopting…' : 'Verify evidence & adopt'}
        </Button>
        {!canApprove && (
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }} data-testid="adopt-requires-approve">
            Adopting takes ownership of live resources — it requires the <code>workloads.approve</code> permission.
          </Typography>
        )}
      </Box>
    </Box>
  )
}

function AdoptedSummary({
  result,
  fromAnotherInstallation,
}: {
  result: AdoptionResult
  fromAnotherInstallation: boolean
}) {
  const claims = result.adoptedPvcNames ?? []
  const removed = [...new Set(result.removedObjectNames ?? [])]

  if (!fromAnotherInstallation) {
    return (
      <>
        Adopted {(result.adoptedObjectNames ?? []).length} object(s) and {claims.length} volume claim(s).
      </>
    )
  }

  return (
    <Stack spacing={0.5}>
      <Typography variant="body2">Removed: {removed.join(', ') || 'nothing'}</Typography>
      <Typography variant="body2">Kept volume claims: {claims.join(', ') || 'none'}</Typography>
      {claims.length > 0 && (
        <Typography variant="body2">
          Install the same plugin and choose Restore previous data to use them. They are also listed under Retained
          data.
        </Typography>
      )}
    </Stack>
  )
}

function extractEvidenceFailures(error: unknown): string[] | null {
  const data = errorData(error)
  if (!data || typeof data !== 'object') return null
  const record = data as Record<string, unknown>
  if (!('outcome' in record)) return null
  if (adoptionOutcomeName(record.outcome as number | string) !== 'EvidenceNotVerified') return null
  const failures = record.failures
  return Array.isArray(failures) ? failures.map(String) : []
}

function extractRetryableMessage(error: unknown): string | null {
  if (!error) return null
  if (extractEvidenceFailures(error) !== null) return null
  if (error instanceof Error && error.message) return error.message
  return null
}

function errorData(error: unknown): unknown {
  if (error && typeof error === 'object' && 'data' in error) {
    return (error as { data: unknown }).data
  }
  return null
}
