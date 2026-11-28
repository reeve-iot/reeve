import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { WorkloadForgetResponse } from '../../../contracts/generated/workloads'

export function WorkloadForgetResultDialog({
  result,
  onClose,
}: {
  result: WorkloadForgetResponse | null
  onClose: () => void
}) {
  return (
    <Dialog open={result !== null} onClose={onClose} data-testid="workload-forget-result">
      <DialogTitle>Workload forgotten</DialogTitle>
      <DialogContent>{result ? <LeftBehind result={result} /> : null}</DialogContent>
      <DialogActions>
        <Button variant="contained" onClick={onClose}>Close</Button>
      </DialogActions>
    </Dialog>
  )
}

function LeftBehind({ result }: { result: WorkloadForgetResponse }) {
  return (
    <Stack spacing={1.5}>
      <DialogContentText>
        The platform no longer tracks {result.workloadId}. Clean up whatever remains on the environment side.
      </DialogContentText>
      {result.credentialRevokeError ? (
        <Alert severity="error" data-testid="workload-forget-revoke-error">
          Its credentials could not be revoked and may still be valid: {result.credentialRevokeError}
        </Alert>
      ) : null}
      <Section title="Workload instance id (the instance label on the runtime's objects)">
        <Typography variant="body2">{result.workloadInstanceId}</Typography>
      </Section>
      <Section title="Plugin">
        <Typography variant="body2">{result.pluginTypeId} (instance {result.pluginInstanceId})</Typography>
      </Section>
      <Section title="Terminating since">
        <Typography variant="body2">{result.terminatingSinceUtc}</Typography>
      </Section>
      <Section title="Retention the uninstall chose (not carried out)">
        <Typography variant="body2">{result.retention}</Typography>
      </Section>
      <Section title="Provider">
        <Typography variant="body2">{result.provider ?? 'None: the workload was never bound to a provider.'}</Typography>
      </Section>
      <Section title="Volumes">
        {result.volumes.length === 0 ? (
          <Typography variant="body2">None declared.</Typography>
        ) : (
          result.volumes.map((volume) => (
            <Typography key={volume.resourceName} variant="body2">
              {volume.resourceName} ({volume.volumeId})
            </Typography>
          ))
        )}
      </Section>
      <Section title="Restore claims kept">
        {result.restoreClaims.length === 0 ? (
          <Typography variant="body2">None.</Typography>
        ) : (
          result.restoreClaims.map((claim) => (
            <Typography key={claim} variant="body2">{claim}</Typography>
          ))
        )}
      </Section>
      {result.lastTeardownMessage ? (
        <Section title="Last teardown message">
          <Typography variant="body2">{result.lastTeardownMessage}</Typography>
        </Section>
      ) : null}
    </Stack>
  )
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <div>
      <Typography variant="subtitle2">{title}</Typography>
      {children}
    </div>
  )
}
