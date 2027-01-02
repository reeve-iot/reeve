import { workloadQueryKeys } from '../queryKeys'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Alert,
  Box,
  Button,
  Card,
  CardContent,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
  Stack,
  Typography,
} from '@mui/material'

import { apiClient } from '../../../lib/api'
import { isProviderUnavailable } from '../../../lib/http'
import type { WorkloadOrphan } from '../../../contracts/workloadContracts'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../../auth/authStore'

export function WorkloadOrphansCard() {
  const queryClient = useQueryClient()
  const workloadOperationsOn = useIsCapabilityOn('workloadOperations')
  const [pendingForeign, setPendingForeign] = useState<WorkloadOrphan | null>(null)

  const orphansQuery = useQuery({
    queryKey: workloadQueryKeys.orphans,
    queryFn: ({ signal }) => apiClient.workloads.orphans(signal),
    retry: false,
  })

  const purgeMutation = useMutation({
    mutationFn: ({ instanceId, acknowledgeForeign }: { instanceId: string; acknowledgeForeign: boolean }) =>
      apiClient.workloads.purgeOrphan(instanceId, acknowledgeForeign),
    onSuccess: () => {
      setPendingForeign(null)
      void queryClient.invalidateQueries({ queryKey: ['workloads'] })
    },
  })

  if (orphansQuery.isError) {
    const runtimeUnreachable = isProviderUnavailable(orphansQuery.error)
    return (
      <Card data-testid="workload-orphans-card">
        <CardContent>
          <Typography variant="h6" gutterBottom>Stranded workload containers</Typography>
          <Alert severity="error">
            {runtimeUnreachable
              ? 'Could not inspect the container runtime, so whether anything is stranded is unknown. This is not the same as "nothing is stranded" — retry once the runtime is reachable.'
              : 'Could not load stranded workloads. Reload the page to try again.'}
          </Alert>
        </CardContent>
      </Card>
    )
  }

  const orphans = orphansQuery.data ?? []
  if (orphansQuery.isLoading || orphans.length === 0) {
    return null
  }

  return (
    <Card data-testid="workload-orphans-card">
      <CardContent>
        <Typography variant="h6" gutterBottom>Stranded workload containers</Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          These containers are running with no workload record describing them. They still hold their ports and
          volumes, so a replacement workload cannot start while they are there.
        </Typography>

        {workloadOperationsOn ? null : <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

        <Stack spacing={2}>
          {orphans.map((orphan) => (
            <Box
              key={orphan.instanceId}
              data-testid="workload-orphan-row"
              sx={{ display: 'flex', alignItems: 'center', gap: 2, flexWrap: 'wrap' }}
            >
              <Box sx={{ flex: 1, minWidth: 240 }}>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>
                  {orphan.pluginTypeId ?? 'unknown plugin'} · {orphan.workloadId ?? 'unknown workload'}
                </Typography>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                  {orphan.containerNames.join(', ')}
                </Typography>
                {orphan.isForeign && (
                  <Chip
                    size="small"
                    color="warning"
                    sx={{ mt: 0.5 }}
                    data-testid="workload-orphan-foreign-chip"
                    label={`Another installation (${orphan.foreignInstallationId})`}
                  />
                )}
              </Box>

              <Button
                size="small"
                color="error"
                variant="outlined"
                data-testid="workload-orphan-remove"
                disabled={purgeMutation.isPending || !workloadOperationsOn}
                title={workloadOperationsOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                onClick={() =>
                  orphan.isForeign
                    ? setPendingForeign(orphan)
                    : purgeMutation.mutate({ instanceId: orphan.instanceId, acknowledgeForeign: false })
                }
              >
                Remove
              </Button>
            </Box>
          ))}
        </Stack>

        {purgeMutation.isError && (
          <Alert severity="error" sx={{ mt: 2 }}>
            Removing the containers failed. They are still running.
          </Alert>
        )}
      </CardContent>

      <Dialog open={pendingForeign !== null} onClose={() => setPendingForeign(null)}>
        <DialogTitle>Remove another installation&apos;s containers?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            These containers are labelled with installation{' '}
            <strong>{pendingForeign?.foreignInstallationId}</strong>, which is not this one.
          </DialogContentText>
          <DialogContentText sx={{ mt: 2 }}>
            That happens in two very different situations. If this installation&apos;s identity changed — a
            restore that did not include its settings, or a re-provision — then these are <em>your</em>{' '}
            containers and removing them is the repair. If another Reeve shares this Docker daemon, they belong
            to it and removing them will break it.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setPendingForeign(null)}>Cancel</Button>
          <Button
            color="error"
            data-testid="workload-orphan-confirm-foreign"
            onClick={() =>
              pendingForeign &&
              purgeMutation.mutate({ instanceId: pendingForeign.instanceId, acknowledgeForeign: true })
            }
          >
            Remove them
          </Button>
        </DialogActions>
      </Dialog>
    </Card>
  )
}
