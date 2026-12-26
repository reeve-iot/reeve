import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../../lib/api'
import { CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import { workloadQueryKeys } from '../queryKeys'
import type { WorkloadInstanceCommandResponse, WorkloadKind } from '../../../contracts/generated/workloads'
import { UPDATE_IN_PROGRESS_MESSAGE, asCommandConflict, errorMessage } from './deploymentErrors'

type CommandVerb = 'restart' | 'redeploy' | 'pause' | 'resume' | 'scan'

const RUNTIME_COMMANDS: ReadonlySet<CommandVerb> = new Set(['restart', 'redeploy', 'pause'])
const MANUAL_PROVIDER_HINT = 'The manual provider does not control the runtime; act on your own deployment.'

interface CommandSpec {
  verb: CommandVerb
  label: string
  confirm: string | null
  applicable: (state: string, kind: WorkloadKind | null | undefined) => boolean
  run: (id: string) => Promise<WorkloadInstanceCommandResponse>
}

const REDEPLOY_CONFIRM =
  'Redeploy re-applies the workload\'s current desired spec. Running containers are replaced only if that spec '
  + 'differs from what is running; use Restart to replace them anyway. On Kubernetes, a volume claim still Pending '
  + '(unbound) whose StorageClass differs from the volume\'s own (the class its manifest names, else the default '
  + 'set under Integrations → Workloads) is deleted and created again with that class. A bound claim, a claim '
  + 'adopted from a restore, and a claim whose volume resolves to no class are never replaced. Continue?'

const COMMANDS: readonly CommandSpec[] = [
  {
    verb: 'restart',
    label: 'Restart',
    confirm: null,
    applicable: (s) => s !== 'Suspended',
    run: (id) => apiClient.workloads.restart(id),
  },
  {
    verb: 'redeploy',
    label: 'Redeploy',
    confirm: REDEPLOY_CONFIRM,
    applicable: (s) => s !== 'Suspended',
    run: (id) => apiClient.workloads.redeploy(id),
  },
  {
    verb: 'pause',
    label: 'Pause',
    confirm:
      'Pausing SUSPENDS this workload — its container is scaled to zero and STOPS running (e.g. a Thread/Z-Wave radio goes offline) until you resume. Continue?',
    applicable: (s) => s !== 'Suspended',
    run: (id) => apiClient.workloads.pause(id),
  },
  {
    verb: 'resume',
    label: 'Resume',
    confirm: 'Resume reconciliation for this workload? Reeve will drive it back to the desired state.',
    applicable: (s) => s === 'Suspended',
    run: (id) => apiClient.workloads.resume(id),
  },
  {
    verb: 'scan',
    label: 'Scan',
    confirm: null,
    applicable: (s, kind) => s !== 'Suspended' && kind === 'scan-per-node',
    run: (id) => apiClient.workloads.scan(id),
  },
]

const NO_TARGETS_STATE = 'NoTargets'
const NO_TARGETS_MESSAGE = 'no eligible nodes scanned'

export interface WorkloadCommandButtonsProps {
  id: string
  canManage: boolean
  state: string
  kind?: WorkloadKind | null
  provider?: string | null
}

export function WorkloadCommandButtons({ id, canManage, state, kind, provider }: WorkloadCommandButtonsProps) {
  const queryClient = useQueryClient()
  const [pendingConfirm, setPendingConfirm] = useState<CommandSpec | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [info, setInfo] = useState<string | null>(null)
  const operationsOn = useIsCapabilityOn('workloadOperations')

  const mutation = useMutation({
    mutationFn: (spec: CommandSpec) => spec.run(id),
    onSuccess: (data) => {
      setError(null)
      if (data.state === NO_TARGETS_STATE) {
        setInfo(NO_TARGETS_MESSAGE)
        return
      }
      setInfo(null)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    },
    onError: (err) => {
      setInfo(null)
      if (asCommandConflict(err)) {
        setError(UPDATE_IN_PROGRESS_MESSAGE)
        return
      }
      setError(errorMessage(err, 'The command failed.'))
    },
  })

  function fire(spec: CommandSpec) {
    setError(null)
    setInfo(null)
    if (spec.confirm) {
      setPendingConfirm(spec)
      return
    }
    mutation.mutate(spec)
  }

  function confirmAndFire() {
    if (!pendingConfirm) return
    const spec = pendingConfirm
    setPendingConfirm(null)
    mutation.mutate(spec)
  }

  if (!canManage) return null

  const applicable = COMMANDS.filter((c) => c.applicable(state, kind))

  return (
    <Stack spacing={1}>
      <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }} useFlexGap>
        {applicable.map((spec) => {
          const refusedByProvider = provider === 'manual' && RUNTIME_COMMANDS.has(spec.verb)
          const refusal = refusedByProvider ? MANUAL_PROVIDER_HINT : undefined
          return (
            <Button
              key={spec.verb}
              variant="outlined"
              size="small"
              disabled={!operationsOn || mutation.isPending || refusedByProvider}
              title={operationsOn ? refusal : CAPABILITY_SWITCHED_OFF_TITLE}
              onClick={() => fire(spec)}
              data-testid={`workload-command-${spec.verb}`}
            >
              {spec.label}
            </Button>
          )
        })}
      </Stack>

      {error ? (
        <Alert severity="error" role="alert" data-testid="workload-command-error" onClose={() => setError(null)}>
          {error}
        </Alert>
      ) : null}

      {info ? (
        <Alert severity="info" role="status" data-testid="workload-command-info" onClose={() => setInfo(null)}>
          {info}
        </Alert>
      ) : null}

      <Dialog open={pendingConfirm !== null} onClose={() => setPendingConfirm(null)}>
        <DialogTitle>{pendingConfirm?.label} workload?</DialogTitle>
        <DialogContent>
          <DialogContentText>{pendingConfirm?.confirm}</DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPendingConfirm(null)}>Cancel</Button>
          <Button variant="contained" color="warning" onClick={confirmAndFire}>
            {pendingConfirm?.label}
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
