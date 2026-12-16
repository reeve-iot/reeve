import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import MenuItem from '@mui/material/MenuItem'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import type { RenderedWorkloadArtifact, WorkloadArtifactResponse } from '../../../contracts/generated/workloads'
import { workloadQueryKeys } from '../queryKeys'
import { PLUGIN_POOL_APPLICATION_TYPE } from '../../admin/pluginPoolApplications'
import { MEDIA_PLANE_APPLICATION_TYPE } from '../../admin/media-plane/MediaPlaneDeployment'
import { CopyableSnippet } from '../wizard/CopyableSnippet'

interface ArtifactFormatOption {
  value: string
  label: string
}

const FORMAT_OPTIONS: readonly ArtifactFormatOption[] = [
  { value: 'compose', label: 'Docker Compose' },
  { value: 'kubernetes', label: 'Kubernetes manifest' },
  { value: 'helm-values', label: 'Helm values' },
  { value: 'env', label: 'Environment (.env)' },
]

interface ArtifactView {
  data: WorkloadArtifactResponse | undefined
  busy: boolean
  error: Error | null
  done: boolean
}

function renderedWorkloadBody(workload: RenderedWorkloadArtifact) {
  if (workload.error) {
    return (
      <Alert severity="error" sx={{ mt: 0.5 }}>
        This workload could not be rendered: {workload.error}
      </Alert>
    )
  }
  return (
    <>
      <CopyableSnippet text={workload.primaryContent} label="Copy the artifact" />
      {workload.secretOneLiner ? (
        <Box sx={{ mt: 1 }}>
          <Typography variant="caption" color="textSecondary">
            Out-of-band secret (run this separately):
          </Typography>
          <CopyableSnippet text={workload.secretOneLiner} label="Copy the secret command" />
        </Box>
      ) : null}
      {workload.notes.length > 0 ? (
        <Typography variant="body2" component="ul" sx={{ pl: 2, mt: 0.5, mb: 0 }}>
          {workload.notes.map((note, index) => (
            <li key={index}>{note}</li>
          ))}
        </Typography>
      ) : null}
    </>
  )
}

function renderedWorkloadEntry(workload: RenderedWorkloadArtifact) {
  return (
    <Box key={workload.workloadId} data-testid={`workload-artifact-${workload.workloadId}`}>
      <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
        {workload.workloadId}
      </Typography>
      {renderedWorkloadBody(workload)}
    </Box>
  )
}

function artifactResult(data: WorkloadArtifactResponse) {
  return (
    <Box sx={{ mt: 1 }} data-testid="workload-artifacts-result">
      {data.externalGatewayUrlWarnings.length > 0 ? (
        <Alert severity="info" sx={{ mb: 1 }}>
          <Typography variant="body2" component="ul" sx={{ pl: 2, m: 0 }}>
            {data.externalGatewayUrlWarnings.map((warning, index) => (
              <li key={index}>{warning}</li>
            ))}
          </Typography>
        </Alert>
      ) : null}
      <Stack spacing={2}>{data.workloads.map(renderedWorkloadEntry)}</Stack>
    </Box>
  )
}

function revealWarning(pluginTypeId: string) {
  if (pluginTypeId === PLUGIN_POOL_APPLICATION_TYPE) {
    return (
      'The rendered artifact embeds the pool\'s LIVE token, REEVE_POOL_TOKEN. A render issues no new one, and ' +
      'rotating the workload token does not revoke it: give the pool a new token in Plugins, Pools. Copy it, apply ' +
      'it, and do not leave it lying around.'
    )
  }
  if (pluginTypeId === MEDIA_PLANE_APPLICATION_TYPE) {
    return (
      'The rendered artifact embeds the media plane\'s LIVE password, MTX_AUTHINTERNALUSERS_0_PASS. A render issues ' +
      'no new one, and rotating the workload token does not change it: remove the media plane with its data in ' +
      'Integrations, Media Plane and deploy it again. Copy it, apply it, and do not leave it lying around.'
    )
  }
  return (
    'The rendered artifact embeds a LIVE gateway token. Each render issues a new token, and the ones issued ' +
    'before stay valid until you rotate the token. Copy it, apply it, and do not leave it lying around.'
  )
}

function artifactOutcome(shown: ArtifactView) {
  if (shown.busy) {
    return (
      <Box sx={{ mt: 1 }}>
        <CircularProgress size={16} />
      </Box>
    )
  }
  if (shown.error) {
    return (
      <Alert severity="error" sx={{ mt: 1 }} data-testid="workload-artifacts-error">
        {shown.error instanceof ApiError && shown.error.message
          ? shown.error.message
          : 'The artifact could not be rendered.'}
      </Alert>
    )
  }
  return shown.data ? artifactResult(shown.data) : null
}

export function WorkloadArtifactsPanel({
  id,
  pluginTypeId,
  canApprove,
}: {
  id: string
  pluginTypeId: string
  canApprove: boolean
}) {
  const [format, setFormat] = useState<string>('compose')
  const [revealToken, setRevealToken] = useState(false)
  const [rendered, setRendered] = useState(false)

  const operationsOn = useIsCapabilityOn('workloadOperations')
  const effectiveReveal = canApprove && operationsOn && revealToken

  const artifactQuery = useQuery({
    queryKey: [...workloadQueryKeys.artifacts(id), format],
    queryFn: ({ signal }) => apiClient.workloads.artifacts(id, { format }, signal),
    enabled: rendered && !effectiveReveal,
    gcTime: 0,
    staleTime: 0,
  })

  const reveal = useMutation({
    mutationFn: (selected: string) => apiClient.workloads.revealArtifacts(id, { format: selected }),
  })

  const shown = effectiveReveal
    ? { data: reveal.data, busy: reveal.isPending, error: reveal.error, done: reveal.data !== undefined }
    : { data: artifactQuery.data, busy: artifactQuery.isFetching, error: artifactQuery.error, done: rendered }

  return (
    <Box data-testid={`workload-artifacts-panel-${id}`}>
      <Typography variant="subtitle2" color="textSecondary" gutterBottom>
        Deployment artifact
      </Typography>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
        Render the manual-mode artifact to deploy this workload by hand — or after a token rotation, to pick
        up the new token.
      </Typography>

      <Stack direction="row" spacing={2} sx={{ alignItems: 'center', flexWrap: 'wrap' }} useFlexGap>
        <TextField
          select
          size="small"
          label="Format"
          value={format}
          onChange={(event) => {
            setFormat(event.target.value)
            reveal.reset()
          }}
          data-testid="workload-artifacts-format-select"
          sx={{ minWidth: 200 }}
        >
          {FORMAT_OPTIONS.map((option) => (
            <MenuItem key={option.value} value={option.value}>
              {option.label}
            </MenuItem>
          ))}
        </TextField>

        {canApprove ? (
          <FormControlLabel
            data-testid="workload-artifacts-reveal-toggle"
            title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            control={
              <Switch
                size="small"
                checked={revealToken && operationsOn}
                disabled={!operationsOn}
                onChange={(event) => {
                  setRevealToken(event.target.checked)
                  reveal.reset()
                }}
                slotProps={{ input: { 'aria-label': 'Reveal live token' } }}
              />
            }
            label="Reveal live token"
          />
        ) : null}

        <Button
          variant="outlined"
          size="small"
          onClick={() => {
            if (effectiveReveal) {
              reveal.mutate(format)
              return
            }
            setRendered(true)
            void artifactQuery.refetch()
          }}
          disabled={shown.busy}
          data-testid="workload-artifacts-render-button"
        >
          {shown.busy ? 'Rendering…' : shown.done ? 'Re-render' : 'Render artifact'}
        </Button>
      </Stack>
      {canApprove && !operationsOn ? <CapabilitySwitchedOffNotice sx={{ mt: 1 }} /> : null}

      {effectiveReveal ? (
        <Alert severity="warning" sx={{ mt: 1 }} data-testid="workload-artifacts-reveal-warning">
          {revealWarning(pluginTypeId)}
        </Alert>
      ) : null}

      {artifactOutcome(shown)}
    </Box>
  )
}
