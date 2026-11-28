import { Fragment, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import Chip from '@mui/material/Chip'
import IconButton from '@mui/material/IconButton'
import Collapse from '@mui/material/Collapse'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import KeyboardArrowDown from '@mui/icons-material/KeyboardArrowDown'
import KeyboardArrowUp from '@mui/icons-material/KeyboardArrowUp'
import { apiClient } from '../../../lib/api'
import { usePermissions } from '../../auth/authStore'
import { IntegrationsPageShell } from './shared'
import { Timestamp } from '../../../lib/Timestamp'

export function SecretProvidersPage() {
  const permissions = usePermissions()
  const canBind = permissions.includes('secrets.bind')
  const providers = useQuery({ queryKey: ['secrets', 'provider-status'], queryFn: ({ signal }) => apiClient.secrets.providerStatus(signal) })
  const [confirmed, setConfirmed] = useState(false)
  const [expanded, setExpanded] = useState<string | null>(null)
  const refresh = useMutation({ mutationFn: ({ signal }: { signal: AbortSignal }) => apiClient.secrets.refreshReferences(signal), onSettled: () => setConfirmed(false) })

  return (
    <IntegrationsPageShell title="Secret providers" error={providers.error} canManage={canBind}>
      {refresh.isSuccess && <Alert severity="success">Reference refresh was accepted across the cluster.</Alert>}
      {refresh.isError && <Alert severity="error">Reference refresh failed: {refresh.error.message}</Alert>}
      <Card><CardContent>
        <Stack spacing={2}>
          <Typography variant="h6">Configured providers</Typography>
          <Typography variant="caption" color="textSecondary">Status, renewal, and unresolved reference data are for this replica.</Typography>
          {providers.data?.unresolvedReferenceCount != null && <Alert severity={providers.data.unresolvedReferenceCount ? 'warning' : 'success'}>
            {providers.data.unresolvedReferenceCount} unresolved references on this replica{providers.data.unresolvedReferencesAsOf ? <> · checked <Timestamp value={providers.data.unresolvedReferencesAsOf} /></> : ''}
          </Alert>}
          {providers.data?.providers.length ? <Box sx={{ overflowX: 'auto' }}><Table size="small" aria-label="Configured secret providers">
            <TableHead><TableRow><TableCell /><TableCell>Provider</TableCell><TableCell>Type</TableCell><TableCell>Status (this replica)</TableCell><TableCell>Last check</TableCell></TableRow></TableHead>
            <TableBody>{providers.data.providers.map((provider) => <Fragment key={provider.id}>
              <TableRow key={provider.id} hover>
                <TableCell padding="checkbox"><IconButton size="small" aria-label={`Details for ${provider.id}`} onClick={() => setExpanded(expanded === provider.id ? null : provider.id)}>{expanded === provider.id ? <KeyboardArrowUp /> : <KeyboardArrowDown />}</IconButton></TableCell>
                <TableCell>{provider.id}</TableCell><TableCell>{provider.type}</TableCell>
                <TableCell><Chip size="small" label={provider.healthStatus} color={provider.healthStatus === 'healthy' ? 'success' : provider.healthStatus === 'degraded' ? 'warning' : 'default'} /></TableCell>
                <TableCell><Timestamp value={provider.lastCheckedAt} fallback="Unknown" /></TableCell>
              </TableRow>
              <TableRow><TableCell colSpan={5} sx={{ py: 0 }}><Collapse in={expanded === provider.id} unmountOnExit><Stack spacing={0.5} sx={{ py: 1.5, overflowWrap: 'anywhere' }}>
                <Typography variant="body2">{provider.healthReason ? `Health reason: ${provider.healthReason}` : 'No health failure reported.'}</Typography>
                <Typography variant="body2">Address: {provider.address ?? '—'} · KV mount: {provider.kvMount ?? '—'} · Auth: {provider.authMethod ?? '—'}{provider.authRole ? ` · Role: ${provider.authRole}` : ''}{provider.authMountPath ? ` · Mount path: ${provider.authMountPath}` : ''}</Typography>
                <Typography variant="body2">Allowed prefixes: {provider.allowedPrefixes.length ? provider.allowedPrefixes.join(', ') : 'None'} · CA: {provider.caSource ?? 'system'} · Next renewal on this replica: <Timestamp value={provider.nextRenewalAt} variant="absolute" fallback="Not tracked" /></Typography>
              </Stack></Collapse></TableCell></TableRow>
            </Fragment>)}</TableBody>
          </Table></Box> : null}
          {providers.data?.providers.length === 0 && <Typography color="textSecondary">No providers are configured.</Typography>}
          {canBind && (confirmed ? (
            <Stack direction="row" spacing={1}>
              <Button variant="contained" onClick={() => refresh.mutate({ signal: AbortSignal.timeout(30_000) })} disabled={refresh.isPending}>Refresh references</Button>
              <Button onClick={() => setConfirmed(false)} disabled={refresh.isPending}>Cancel</Button>
            </Stack>
          ) : (
            <Button variant="outlined" onClick={() => setConfirmed(true)} disabled={refresh.isPending}>Refresh secret references</Button>
          ))}
        </Stack>
      </CardContent></Card>
    </IntegrationsPageShell>
  )
}
