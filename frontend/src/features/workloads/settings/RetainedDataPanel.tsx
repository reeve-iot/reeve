import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../../lib/api'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'
import { getHealthTone } from '../../ui/statusTone'
import { toneToChipColor } from '../../admin/integrations/helpers'
import { workloadQueryKeys } from '../queryKeys'
import type { RetainedVolumeSummary } from '../../../contracts/generated/workloads'
import { Timestamp } from '../../../lib/Timestamp'

const STALE_RETENTION_DAYS = 90

function daysSince(retainedAtUtc: string): number {
  const retained = new Date(retainedAtUtc).getTime()
  if (Number.isNaN(retained)) {
    return 0
  }
  return Math.floor((Date.now() - retained) / (24 * 60 * 60 * 1000))
}

function criticalityTone(criticality: string) {
  const n = criticality.trim().toLowerCase()
  if (n === 'critical') return 'error' as const
  if (n === 'recoverable') return 'warning' as const
  return 'default' as const
}

export function RetainedDataPanel({ canApprove, canManage }: { canApprove: boolean; canManage: boolean }) {
  const queryClient = useQueryClient()
  const listQuery = useQuery({
    queryKey: workloadQueryKeys.retainedVolumesAll,
    queryFn: ({ signal }) => apiClient.workloads.retainedVolumes.listAll(signal),
  })

  const workloadOperationsOn = useIsCapabilityOn('workloadOperations')
  const [purgeTarget, setPurgeTarget] = useState<RetainedVolumeSummary | null>(null)
  const [dismissTarget, setDismissTarget] = useState<RetainedVolumeSummary | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)

  function invalidate() {
    void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.retainedVolumesAll })
  }

  const purgeMutation = useMutation({
    mutationFn: (id: string) => apiClient.workloads.retainedVolumes.purge(id),
    onSuccess: () => {
      setPurgeTarget(null)
      setActionError(null)
      invalidate()
    },
    onError: (error: Error) => {
      setPurgeTarget(null)
      setActionError(error.message)
    },
  })

  const dismissMutation = useMutation({
    mutationFn: (id: string) => apiClient.workloads.retainedVolumes.reattach(id),
    onSuccess: () => {
      setDismissTarget(null)
      setActionError(null)
      invalidate()
    },
    onError: (error: Error) => {
      setDismissTarget(null)
      setActionError(error.message)
    },
  })

  const items = listQuery.data?.items ?? []

  return (
    <Card elevation={1} sx={{ borderRadius: 2 }}>
      <CardContent sx={{ p: 3 }}>
        <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
          Retained data
        </Typography>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Detached volumes awaiting a decision
        </Typography>
        {workloadOperationsOn || !canManage ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Volumes retained after a workload was uninstalled, relocated or adopted from another installation. To REUSE one, reinstall the plugin, or
          deploy the Reeve application again, and choose Restore previous data. Dismiss removes a volume from this list and the restore offers
          (the stored data is left untouched); Purge permanently frees the storage. Rows older than{' '}
          {STALE_RETENTION_DAYS} days are flagged.
        </Typography>

        {actionError && (
          <Alert severity="error" role="alert" sx={{ mb: 2 }} onClose={() => setActionError(null)}>
            {actionError}
          </Alert>
        )}

        {listQuery.isError && (
          <Alert severity="error" role="alert">
            Couldn&apos;t load retained volumes: {(listQuery.error as Error).message}
          </Alert>
        )}

        {!listQuery.isError && items.length === 0 && (
          <Typography variant="body2" color="textSecondary" data-testid="retained-empty">
            {listQuery.isLoading ? 'Loading…' : 'No retained volumes. All storage is either in use or already freed.'}
          </Typography>
        )}

        {items.length > 0 && (
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Resource</TableCell>
                <TableCell>Criticality</TableCell>
                <TableCell>Size</TableCell>
                <TableCell>Provider</TableCell>
                <TableCell>Retained</TableCell>
                {canManage ? <TableCell align="right">Actions</TableCell> : null}
              </TableRow>
            </TableHead>
            <TableBody>
              {items.map((v) => {
                const age = daysSince(v.retainedAtUtc)
                const isStale = age >= STALE_RETENTION_DAYS
                return (
                  <TableRow key={v.id} data-testid={`retained-row-${v.id}`}>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontWeight: 600 }}>
                        {v.resourceName}
                      </Typography>
                      <Typography variant="caption" color="textSecondary">
                        {v.pluginTypeId} · {v.workloadId}
                      </Typography>
                    </TableCell>
                    <TableCell>
                      <Chip size="small" label={v.criticality} color={criticalityTone(v.criticality)} />
                    </TableCell>
                    <TableCell>{v.size ?? '—'}</TableCell>
                    <TableCell>
                      <Chip
                        size="small"
                        variant="outlined"
                        label={v.provider}
                        color={toneToChipColor(getHealthTone(v.provider))}
                      />
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                        <Typography variant="body2">
                          <Timestamp value={v.retainedAtUtc} />
                        </Typography>
                        {isStale && (
                          <Tooltip title={`Retained ${age} days ago — older than ${STALE_RETENTION_DAYS} days`}>
                            <Chip
                              size="small"
                              color="warning"
                              icon={<WarningAmberIcon fontSize="small" />}
                              label={`${age}d`}
                              data-testid="retained-stale-flag"
                            />
                          </Tooltip>
                        )}
                      </Stack>
                    </TableCell>
                    {canManage ? (
                      <TableCell align="right">
                        <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}>
                          <Tooltip title={workloadOperationsOn ? '' : CAPABILITY_SWITCHED_OFF_TITLE}>
                            <span>
                              <Button
                                size="small"
                                variant="outlined"
                                onClick={() => {
                                  setActionError(null)
                                  setDismissTarget(v)
                                }}
                                disabled={!workloadOperationsOn || dismissMutation.isPending}
                                data-testid={`retained-dismiss-${v.id}`}
                              >
                                Dismiss
                              </Button>
                            </span>
                          </Tooltip>
                          <Tooltip title={!workloadOperationsOn ? CAPABILITY_SWITCHED_OFF_TITLE : canApprove ? '' : 'Requires the workloads.approve permission'}>
                            <span>
                              <Button
                                size="small"
                                color="error"
                                variant="outlined"
                                onClick={() => {
                                  setActionError(null)
                                  setPurgeTarget(v)
                                }}
                                disabled={!canApprove || !workloadOperationsOn || purgeMutation.isPending}
                              >
                                Purge
                              </Button>
                            </span>
                          </Tooltip>
                        </Stack>
                      </TableCell>
                    ) : null}
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        )}
      </CardContent>

      <Dialog open={purgeTarget !== null} onClose={() => setPurgeTarget(null)}>
        <DialogTitle>Permanently purge this volume?</DialogTitle>
        <DialogContent>
          <DialogContentText component="div">
            <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>
              {purgeTarget?.resourceName}
            </Typography>
            <Typography variant="body2" sx={{ mb: 1 }}>
              Criticality: <strong>{purgeTarget?.criticality}</strong>
            </Typography>
            {purgeTarget?.criticalityDescription && (
              <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
                {purgeTarget.criticalityDescription}
              </Typography>
            )}
            <Typography variant="body2" color="errorText">
              This permanently deletes the stored data and frees its storage. It cannot be undone.
            </Typography>
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPurgeTarget(null)}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            onClick={() => purgeTarget && purgeMutation.mutate(purgeTarget.id)}
            disabled={purgeMutation.isPending}
            data-testid="purge-confirm-button"
          >
            {purgeMutation.isPending ? 'Purging…' : 'Purge'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={dismissTarget !== null} onClose={() => setDismissTarget(null)}>
        <DialogTitle>Dismiss this retained volume?</DialogTitle>
        <DialogContent>
          <DialogContentText component="div">
            <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>
              {dismissTarget?.resourceName}
            </Typography>
            <Typography variant="body2" sx={{ mb: 1 }}>
              Criticality: <strong>{dismissTarget?.criticality}</strong>
            </Typography>
            {dismissTarget?.criticalityDescription && (
              <Typography variant="body2" color="textSecondary" sx={{ mb: 1 }}>
                {dismissTarget.criticalityDescription}
              </Typography>
            )}
            <Typography variant="body2">
              Dismissing removes this volume from the reinstall Restore offers and from this list. The stored data
              is untouched, but you won&apos;t be able to pick it at reinstall. Don&apos;t dismiss if you plan to
              restore it. To free its storage instead, use Purge.
            </Typography>
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDismissTarget(null)}>Cancel</Button>
          <Button
            variant="contained"
            onClick={() => dismissTarget && dismissMutation.mutate(dismissTarget.id)}
            disabled={dismissMutation.isPending}
            data-testid="dismiss-confirm-button"
          >
            {dismissMutation.isPending ? 'Dismissing…' : 'Dismiss'}
          </Button>
        </DialogActions>
      </Dialog>
    </Card>
  )
}
