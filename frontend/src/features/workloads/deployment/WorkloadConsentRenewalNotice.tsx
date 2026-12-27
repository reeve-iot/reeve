import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { CAPABILITY_SWITCHED_OFF_TITLE, CapabilitySwitchedOffNotice } from '../../../components/CapabilitySwitchedOffNotice'
import { hasPermission, useIsCapabilityOn, usePermissions } from '../../auth/authStore'
import { workloadQueryKeys } from '../queryKeys'
import { PrivilegeLine } from '../wizard/WorkloadConsentPanel'
import { errorMessage } from './deploymentErrors'

export function WorkloadConsentRenewalNotice({ pluginTypeId }: { pluginTypeId: string }) {
  const queryClient = useQueryClient()
  const permissions = usePermissions()
  const canApprove = hasPermission('workloads.approve', permissions)
  const privilegedInstallOn = useIsCapabilityOn('privilegedInstall')
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const [open, setOpen] = useState(false)

  const renewalQuery = useQuery({
    queryKey: workloadQueryKeys.consentRenewal(pluginTypeId),
    queryFn: ({ signal }) => apiClient.workloads.consentRenewal.get(pluginTypeId, signal),
  })

  const renewMutation = useMutation({
    mutationFn: (requirementsFingerprint: string) =>
      apiClient.workloads.consentRenewal.renew(pluginTypeId, { requirementsFingerprint }),
    onSuccess: (response) => {
      queryClient.setQueryData(workloadQueryKeys.consentRenewal(pluginTypeId), response)
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
      setOpen(false)
    },
    onError: () => {
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.consentRenewal(pluginTypeId) })
    },
  })

  const renewal = renewalQuery.data
  const workloads = renewal?.workloads ?? []
  if (!renewal || workloads.length === 0) return null

  const fingerprint = renewal.requirementsFingerprint
  const blockedByCapability = !pluginInstallOn || (renewal.requiresPrivilegedInstall && !privilegedInstallOn)

  return (
    <Alert
      severity="warning"
      role="alert"
      data-testid="workload-consent-renewal"
      action={
        <Button color="inherit" size="small" onClick={() => setOpen(true)} data-testid="workload-consent-renewal-review">
          Review and consent
        </Button>
      }
    >
      <AlertTitle>Workload consent needed</AlertTitle>
      {workloads.length === 1 ? 'A workload of this plugin requires' : 'Workloads of this plugin require'} more than
      its recorded consent covers, so it is suspended until you consent again.
      <Dialog open={open} onClose={() => setOpen(false)} maxWidth="sm" fullWidth>
        <DialogTitle>Consent to what the workloads require now</DialogTitle>
        <DialogContent>
          <Stack spacing={2}>
            {workloads.map((workload) => (
              <Box key={workload.workloadId} data-testid={`workload-consent-renewal-${workload.workloadId}`}>
                <Typography variant="subtitle2" sx={{ fontFamily: 'monospace' }}>
                  {workload.workloadId}
                </Typography>
                <Stack spacing={0.5} sx={{ mt: 0.5 }}>
                  {workload.privileges.map((item) => (
                    <PrivilegeLine key={`${item.code}-${item.label}`} item={item} />
                  ))}
                </Stack>
                <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
                  Not covered by the recorded consent: {workload.uncovered.join(', ')}
                </Typography>
                {workload.reinstallReason && (
                  <Typography
                    variant="body2"
                    sx={{ mt: 0.5, fontWeight: 600 }}
                    data-testid={`workload-consent-renewal-reinstall-${workload.workloadId}`}
                  >
                    {workload.reinstallReason}
                  </Typography>
                )}
              </Box>
            ))}
            {!renewal.renewable && (
              <Alert severity="info" data-testid="workload-consent-renewal-reinstall">
                Consent for this change cannot be given here. Reinstall the plugin to review and consent to it.
              </Alert>
            )}
            {renewal.renewable && blockedByCapability && <CapabilitySwitchedOffNotice />}
            {renewal.renewable && !canApprove && (
              <Typography variant="caption" color="textSecondary" data-testid="workload-consent-renewal-requires-approve">
                Consenting requires the <code>workloads.approve</code> permission.
              </Typography>
            )}
            {renewMutation.error && (
              <Alert severity="error" role="alert">
                {errorMessage(renewMutation.error, 'Could not record the consent.')}
              </Alert>
            )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setOpen(false)}>{renewal.renewable ? 'Cancel' : 'Close'}</Button>
          {renewal.renewable && fingerprint && (
            <Button
              variant="contained"
              color="warning"
              disabled={!canApprove || blockedByCapability || renewMutation.isPending}
              title={blockedByCapability ? CAPABILITY_SWITCHED_OFF_TITLE : undefined}
              onClick={() => renewMutation.mutate(fingerprint)}
              data-testid="workload-consent-renewal-confirm"
            >
              {renewMutation.isPending ? 'Consenting…' : 'Consent'}
            </Button>
          )}
        </DialogActions>
      </Dialog>
    </Alert>
  )
}
