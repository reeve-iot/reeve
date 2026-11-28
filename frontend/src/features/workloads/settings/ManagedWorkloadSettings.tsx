import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { Timestamp } from '../../../lib/Timestamp'
import { managedSecretText } from './managedSecrets'
import { providerLabel } from '../providerLabels'
import type {
  WorkloadManagedFeatureState,
  WorkloadManagedSecret,
  WorkloadProviderSwitchPendingState,
  WorkloadProviderInfo,
} from '../../../contracts/generated/workloads'

const SHORT_SHA_LENGTH = 8

function shortSha(sha: string): string {
  return sha.slice(0, SHORT_SHA_LENGTH)
}

export function ManagedSecretValue({ secret, label, testId }: { secret: WorkloadManagedSecret; label: string; testId: string }) {
  return (
    <Box data-testid={testId}>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        {label}
      </Typography>
      <Chip size="small" variant="outlined" label={managedSecretText(secret)} />
    </Box>
  )
}

export function ManagedFeatureStatus({ title, state }: { title: string; state: WorkloadManagedFeatureState }) {
  const active = state.active ?? null
  const pending = state.pending ?? null
  return (
    <Box
      data-testid={`managed-status-${state.feature}`}
      sx={{ border: '1px solid', borderColor: 'divider', borderRadius: 2, p: 2 }}
    >
      <Typography variant="subtitle2" sx={{ fontWeight: 700, mb: 1 }}>
        {title}
      </Typography>
      <Stack spacing={0.75}>
        <Typography variant="body2">
          <Typography component="span" variant="body2" color="textSecondary">
            Declared:{' '}
          </Typography>
          {state.declaredSha ? <code>{shortSha(state.declaredSha)}</code> : 'nothing declared'}
        </Typography>
        <Typography variant="body2">
          <Typography component="span" variant="body2" color="textSecondary">
            Active:{' '}
          </Typography>
          {active ? (
            <>
              version {active.version} (<code>{shortSha(active.sha)}</code>), activated <Timestamp value={active.activatedAtUtc} />
            </>
          ) : (
            'running on the database settings (version 0)'
          )}
        </Typography>
        {pending && (
          <Alert severity="warning" data-testid={`managed-pending-${state.feature}`} sx={{ mt: 0.5 }}>
            <Typography variant="body2" sx={{ fontWeight: 600 }}>
              Waiting to activate ({pending.code}) since <Timestamp value={pending.sinceUtc} />
            </Typography>
            <Typography variant="body2">{pending.reason}</Typography>
          </Alert>
        )}
        {state.notServedReason && (
          <Alert severity="error" data-testid={`managed-not-served-${state.feature}`} sx={{ mt: 0.5 }}>
            {state.notServedReason}
          </Alert>
        )}
        {state.declarationError && (
          <Alert severity="error" data-testid={`managed-declaration-error-${state.feature}`} sx={{ mt: 0.5 }}>
            {state.declarationError}
          </Alert>
        )}
      </Stack>
    </Box>
  )
}

export function ProviderSwitchPendingBanner({
  pending,
  providers,
}: {
  pending: WorkloadProviderSwitchPendingState
  providers: WorkloadProviderInfo[]
}) {
  const target = providerLabel(pending.declaredTarget, providers)
  const active = pending.activeProvider ? providerLabel(pending.activeProvider, providers) : null
  return (
    <Alert severity="warning" role="status" data-testid="provider-switch-pending-banner">
      <Typography variant="body2" sx={{ fontWeight: 700, mb: 0.5 }}>
        Provider switch pending
      </Typography>
      <Typography variant="body2" sx={{ mb: 0.5 }}>
        The deployment declares {target}; {active ? `${active} is the active provider` : 'no provider is active yet'}.
      </Typography>
      {pending.reason && (
        <Typography variant="body2" sx={{ mb: 0.5 }}>
          Waiting: {pending.reason}
          {pending.sinceUtc && (
            <>
              {' '}(since <Timestamp value={pending.sinceUtc} />)
            </>
          )}
        </Typography>
      )}
      <Typography variant="body2">
        Plugin installs and updates that bring workloads, restores of retained data and adoption are refused until the
        switch completes.
      </Typography>
    </Alert>
  )
}
