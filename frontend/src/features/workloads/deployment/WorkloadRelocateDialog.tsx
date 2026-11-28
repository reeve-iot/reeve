import { useRef, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { workloadQueryKeys } from '../queryKeys'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import type { NodeBoundVolumeResponse, RelocatePlanResponse, UnverifiedVolumeResponse } from '../../../contracts/generated/workloads'
import { asRelocateConflict, errorMessage } from './deploymentErrors'
import { formatNodeSelector } from './workloadParameters'

export function WorkloadRelocateDialog({
  id,
  canApprove,
  currentSelector = {},
}: {
  id: string
  canApprove: boolean
  currentSelector?: Record<string, string>
}) {
  const queryClient = useQueryClient()
  const operationsOn = useIsCapabilityOn('workloadOperations')
  const currentSelectorText = formatNodeSelector(currentSelector)
  const hasCurrentSelector = Object.keys(currentSelector).length > 0
  const [open, setOpen] = useState(false)
  const [selectorText, setSelectorText] = useState(currentSelectorText)
  const [plan, setPlan] = useState<RelocatePlanResponse | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [done, setDone] = useState<{ message: string; leftBehind: NodeBoundVolumeResponse[] } | null>(null)
  const selectorEdits = useRef(0)

  const planMutation = useMutation({
    mutationFn: ({ nodeSelector }: { nodeSelector: Record<string, string>; edit: number }) =>
      apiClient.workloads.relocate.plan(id, { nodeSelector }),
    onMutate: () => setDone(null),
    onSuccess: (result, { edit }) => {
      if (edit !== selectorEdits.current) return
      setError(null)
      setPlan(result)
    },
    onError: (err, { edit }) => {
      if (edit !== selectorEdits.current) return
      const conflict = asRelocateConflict(err)
      setError(conflict ? conflict.message : errorMessage(err, 'Could not plan the relocation.'))
    },
  })

  const executeMutation = useMutation({
    mutationFn: (nodeSelector: Record<string, string>) =>
      apiClient.workloads.relocate.execute(id, { nodeSelector }),
    onSuccess: (result) => {
      setError(null)
      setDone({
        message:
          result.nodeBoundVolumes.length > 0
            ? 'Placement changed. The data below stayed on its node, so the workload will not start on the new node until you move it.'
            : 'Relocated.',
        leftBehind: result.nodeBoundVolumes,
      })
      setPlan(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    },
    onError: (err) => {
      const conflict = asRelocateConflict(err)
      setError(conflict ? conflict.message : errorMessage(err, 'Could not relocate the workload.'))
    },
  })

  function parseSelector(): Record<string, string> {
    const map: Record<string, string> = {}
    for (const raw of selectorText.split(/[\n,]+/)) {
      const line = raw.trim()
      if (!line) continue
      const eq = line.indexOf('=')
      if (eq <= 0) continue
      map[line.slice(0, eq).trim()] = line.slice(eq + 1).trim()
    }
    return map
  }

  function reset() {
    setOpen(false)
    setSelectorText(currentSelectorText)
    selectorEdits.current += 1
    setPlan(null)
    setError(null)
    setDone(null)
  }

  if (!canApprove) return null

  const selector = parseSelector()

  const selectorTextIsBlank = selectorText.trim().length === 0
  const selectorIsUnparseable = !selectorTextIsBlank && Object.keys(selector).length === 0
  const executeDisabled = executeMutation.isPending || selectorIsUnparseable || !operationsOn

  return (
    <>
      <Button
        variant="outlined"
        size="small"
        onClick={() => {
          setSelectorText(currentSelectorText)
          setOpen(true)
        }}
        data-testid="workload-relocate-open"
      >
        Relocate workload
      </Button>

      <Dialog open={open} onClose={reset} maxWidth="sm" fullWidth>
        <DialogTitle>Relocate workload</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <Typography variant="body2" color="textSecondary">
              Move this workload onto nodes matching a new node selector. Enter one <code>label=value</code>{' '}
              pair per line — typically a <code>{'reeve-iot.dev/*'}</code> node label (e.g.{' '}
              <code>reeve-iot.dev/has-zwave-radio=true</code>). Write values bare: quotes are part of the value and
              Kubernetes will not accept them.
            </Typography>

            {hasCurrentSelector ? (
              <Box data-testid="relocate-current-selector">
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 0.5 }}>
                  Current placement
                </Typography>
                <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }} useFlexGap>
                  {Object.entries(currentSelector).map(([key, value]) => (
                    <Chip
                      key={key}
                      size="small"
                      variant="outlined"
                      label={`${key}=${value}`}
                      sx={{ fontFamily: 'monospace' }}
                    />
                  ))}
                </Stack>
              </Box>
            ) : null}

            <TextField
              data-testid="relocate-selector-input"
              label="Node selector"
              placeholder="reeve-iot.dev/has-zwave-radio=true"
              value={selectorText}
              onChange={(event) => {
                setSelectorText(event.target.value)
                selectorEdits.current += 1
                if (plan !== null) {
                  setPlan(null)
                  setError(null)
                }
              }}
              multiline
              minRows={2}
              size="small"
              fullWidth
              error={selectorIsUnparseable}
              helperText={
                selectorIsUnparseable
                  ? 'Each line must be key=value. Nothing here parses, so the selector would be empty — clear the box if you meant to remove the pin.'
                  : selectorTextIsBlank
                    ? 'Empty: removes the node pin, letting this workload be scheduled on any node.'
                    : ' '
              }
            />

            <Button
              variant="outlined"
              onClick={() => planMutation.mutate({ nodeSelector: selector, edit: selectorEdits.current })}
              disabled={planMutation.isPending || selectorIsUnparseable}
              data-testid="workload-relocate-plan"
            >
              {planMutation.isPending ? 'Planning…' : 'Plan relocation'}
            </Button>

            {plan ? (
              <Box data-testid="workload-relocate-plan-result">
                {plan.unverifiedVolumes.length > 0 ? (
                  <Alert severity="warning" sx={{ mb: 1 }} data-testid="relocate-unverified-warning">
                    <AlertTitle>Could not check whether some data is pinned to a node</AlertTitle>
                    <Typography variant="body2" sx={{ mb: 1 }}>
                      Reeve could not read the claim, volume or node of these volumes, so they may be bound to a node
                      this selector excludes. If they are, the workload will not start on the new node until you move
                      that data there yourself.
                    </Typography>
                    <UnverifiedVolumeList volumes={plan.unverifiedVolumes} />
                  </Alert>
                ) : null}
                {plan.nodeBoundVolumes.length > 0 ? (
                  <Alert severity="warning" data-testid="relocate-node-bound-warning">
                    <AlertTitle>Some data stays on its current node</AlertTitle>
                    <Typography variant="body2" sx={{ mb: 1 }}>
                      Relocating does not move or delete these volumes. The workload will not start on the new node
                      until you move this data there yourself.
                    </Typography>
                    <NodeBoundVolumeList volumes={plan.nodeBoundVolumes} />
                  </Alert>
                ) : (
                  <Typography variant="body2" color="textSecondary">
                    No volume was found bound to a node this selector excludes.
                  </Typography>
                )}
              </Box>
            ) : null}

            {operationsOn ? null : <CapabilitySwitchedOffNotice />}
            {error ? (
              <Alert severity="error" data-testid="workload-relocate-error">
                {error}
              </Alert>
            ) : null}
            {done ? (
              <Alert
                severity={done.leftBehind.length > 0 ? 'warning' : 'success'}
                data-testid="workload-relocate-done"
              >
                <Typography variant="body2">{done.message}</Typography>
                {done.leftBehind.length > 0 ? <NodeBoundVolumeList volumes={done.leftBehind} /> : null}
              </Alert>
            ) : null}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={reset}>Close</Button>
          {plan ? (
            <Button
              variant="contained"
              onClick={() => executeMutation.mutate(plan.newNodeSelector)}
              disabled={executeDisabled}
              title={operationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
              data-testid="workload-relocate-execute"
            >
              Relocate
            </Button>
          ) : null}
        </DialogActions>
      </Dialog>
    </>
  )
}

function UnverifiedVolumeList({ volumes }: { volumes: UnverifiedVolumeResponse[] }) {
  return (
    <Stack spacing={1}>
      {volumes.map((vol) => (
        <Box key={vol.volumeId} data-testid={`relocate-unverified-volume-${vol.volumeId}`}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {vol.volumeId}
            </Typography>
            <Chip
              size="small"
              color={vol.criticality === 'Critical' ? 'error' : 'default'}
              label={vol.criticality}
            />
          </Stack>
          {vol.description ? (
            <Typography variant="caption" sx={{ display: 'block' }}>
              {vol.description}
            </Typography>
          ) : null}
          <Typography variant="caption" sx={{ display: 'block', fontFamily: 'monospace' }}>
            PVC {vol.pvcName}
          </Typography>
        </Box>
      ))}
    </Stack>
  )
}

function NodeBoundVolumeList({ volumes }: { volumes: NodeBoundVolumeResponse[] }) {
  return (
    <Stack spacing={1}>
      {volumes.map((vol) => (
        <Box key={vol.volumeId} data-testid={`relocate-volume-${vol.volumeId}`}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              {vol.volumeId}
            </Typography>
            <Chip
              size="small"
              color={vol.criticality === 'Critical' ? 'error' : 'default'}
              label={vol.criticality}
            />
          </Stack>
          {vol.description ? (
            <Typography variant="caption" sx={{ display: 'block' }}>
              {vol.description}
            </Typography>
          ) : null}
          <Typography variant="caption" sx={{ display: 'block', fontFamily: 'monospace' }}>
            PVC {vol.pvcName} on node {vol.boundNode}
          </Typography>
        </Box>
      ))}
    </Stack>
  )
}
