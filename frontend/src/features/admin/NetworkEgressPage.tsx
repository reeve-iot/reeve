import { useEffect, useRef, useState } from 'react'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Tab from '@mui/material/Tab'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Snackbar from '@mui/material/Snackbar'
import Tabs from '@mui/material/Tabs'
import TablePagination from '@mui/material/TablePagination'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import DeleteOutlinedIcon from '@mui/icons-material/DeleteOutlined'
import DownloadIcon from '@mui/icons-material/Download'
import EditOutlinedIcon from '@mui/icons-material/EditOutlined'
import SearchIcon from '@mui/icons-material/Search'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { parseAllowlistPatterns } from './networkEgressUtils'
import { useAuthStore, useIsFeatureManaged } from '../auth/authStore'
import { isFeatureManagedCode } from '../../lib/apiErrors'
import { featureKeys } from '../../contracts/featureKeys'
import type {
  BlockedEgressEntryResponse,
  BlockedEgressFilter,
  UnblockEgressRequest,
} from '../../contracts/generated/plugins'
import type {
  CreateEgressAllowlistRequest,
  EgressAllowlistEntryKind,
  EgressAllowlistEntryResponse,
} from '../../contracts/egress'
import { Timestamp } from '../../lib/Timestamp'
import { formatTimestamp } from '../../lib/formatDate'
import { PageHeader } from '../../components/PageHeader'
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { ManagedSection, ManagedSwitch } from '../../components/ManagedSection'
import { useSeedQuery, writeRow } from '../../lib/useSeedQuery'
import { RetryButton } from '../../components/RetryButton'

const EMPTY_PERMISSIONS: string[] = []

const NOT_FIXABLE_EGRESS_REASONS = new Set([
  'NonHttpScheme',
  'EmbeddedCredentials',
  'DnsUnresolvable',
  'NotAbsoluteUri',
  'Unspecified',
])

type UnblockAffordance = 'public' | 'private' | 'plugin' | 'not-fixable'

function classifyUnblock(reason: string): UnblockAffordance {
  if (reason === 'PluginHostNotAllowlisted') return 'plugin'
  if (reason === 'BlockedPrivateIp') return 'private'
  if (reason === 'HostNotAllowlisted') return 'public'
  if (NOT_FIXABLE_EGRESS_REASONS.has(reason)) return 'not-fixable'
  return 'not-fixable'
}

function AllowlistTab({ canManage, managed }: { canManage: boolean; managed: boolean }) {
  const queryClient = useQueryClient()
  const query = useSeedQuery({
    queryKey: queryKeys.egress.allowlist,
    queryFn: ({ signal }) => apiClient.egress.listAllowlist(signal),
  })

  const [addOpen, setAddOpen] = useState(false)
  const [kind, setKind] = useState<EgressAllowlistEntryKind>('Host')
  const [patternsRaw, setPatternsRaw] = useState('')
  const [note, setNote] = useState('')
  const [addError, setAddError] = useState<string | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<EgressAllowlistEntryResponse | null>(null)
  const [noteTarget, setNoteTarget] = useState<EgressAllowlistEntryResponse | null>(null)
  const [noteDraft, setNoteDraft] = useState('')
  const [actionError, setActionError] = useState<string | null>(null)

  const addMutation = useMutation({
    mutationFn: (body: CreateEgressAllowlistRequest) => apiClient.egress.addAllowlist(body),
    onSuccess: async () => {
      setAddOpen(false)
      setPatternsRaw('')
      setNote('')
      setAddError(null)
    },
    onError: (error: Error) => setAddError(error.message),
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.egress.deleteAllowlistEntry(id),
    onSuccess: async () => {
      setDeleteTarget(null)
    },
    onError: (error: Error) => setActionError(error.message),
  })

  const toggleMutation = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiClient.egress.updateAllowlistEntry(id, { enabled }),
    onSuccess: (saved) => {
      writeRow(queryClient, queryKeys.egress.allowlist, saved)
      setActionError(null)
    },
    onError: (error: Error) => setActionError(error.message),
  })

  const noteMutation = useMutation({
    mutationFn: ({ id, note }: { id: string; note: string | null }) =>
      apiClient.egress.updateAllowlistEntry(id, { note }),
    onSuccess: (saved) => {
      writeRow(queryClient, queryKeys.egress.allowlist, saved)
      setNoteTarget(null)
      setActionError(null)
    },
    onError: (error: Error) => setActionError(error.message),
  })

  function handleAdd() {
    const patterns = parseAllowlistPatterns(patternsRaw)
    if (patterns.length === 0) {
      setAddError('Enter at least one pattern (one per line).')
      return
    }
    const entries = patterns.map((pattern) => ({ kind, pattern, note: note.trim() || null }))
    addMutation.mutate({ entries })
  }

  const entries = query.data ?? []

  return (
    <Box sx={{ mt: 2 }}>
      <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
        Repository syncs and registry pulls (plugin, widget and blueprint repositories, resource indexes and OCI
        registries) follow <code>Repositories:AllowedHosts</code>, not this list, so narrowing it does not stop them.
        Adding a blueprint or widget repository or a resource index is checked against this list, so while it holds a
        Host entry, the repository&apos;s host must be on it too.
      </Typography>
      {managed ? null : (
        <Stack direction="row" sx={{ justifyContent: 'flex-end', mb: 2 }}>
          <Button variant="contained" disabled={!canManage} onClick={() => setAddOpen(true)}>
            Add entries
          </Button>
        </Stack>
      )}

      {query.isError ? (
        <Alert severity="error" sx={{ mb: 2 }} action={<RetryButton onRetry={query.refetch} />}>{query.error?.message}</Alert>
      ) : null}

      <ManagedSection managed={managed}>
      <Paper variant="outlined">
        <TableContainer>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Kind</TableCell>
                <TableCell>Pattern</TableCell>
                <TableCell>Source</TableCell>
                <TableCell>Enabled</TableCell>
                <TableCell>Note</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {query.isLoading && (
                <TableRow>
                  <TableCell colSpan={6} align="center">
                    Loading…
                  </TableCell>
                </TableRow>
              )}
              {!query.isLoading && entries.length === 0 && (
                <TableRow>
                  <TableCell colSpan={6} align="center">
                    No allowlist entries.
                  </TableCell>
                </TableRow>
              )}
              {entries.map((entry) => {
                const readOnly = managed || entry.source === 'config'
                return (
                  <TableRow key={entry.id}>
                    <TableCell>{entry.kind}</TableCell>
                    <TableCell sx={{ fontFamily: 'monospace' }}>{entry.pattern}</TableCell>
                    <TableCell>
                      <Chip size="small" label={entry.source} variant="outlined" />
                    </TableCell>
                    <TableCell>
                      <ManagedSwitch
                        size="small"
                        checked={entry.enabled}
                        disabled={readOnly || !canManage || toggleMutation.isPending}
                        onChange={(event) =>
                          toggleMutation.mutate({ id: entry.id, enabled: event.target.checked })
                        }
                      />
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
                        <span>{entry.note ?? '—'}</span>
                        {!readOnly && canManage ? (
                          <Tooltip title="Edit note">
                            <IconButton
                              aria-label={`Edit note for ${entry.pattern}`}
                              size="small"
                              disabled={noteMutation.isPending}
                              onClick={() => {
                                setNoteTarget(entry)
                                setNoteDraft(entry.note ?? '')
                              }}
                            >
                              <EditOutlinedIcon fontSize="small" />
                            </IconButton>
                          </Tooltip>
                        ) : null}
                      </Stack>
                    </TableCell>
                    <TableCell align="right">
                      {readOnly ? (
                        <Tooltip title={managed ? 'Managed by the deployment configuration' : 'Config-sourced entries are read-only'}>
                          <span>
                            <Chip size="small" label="read-only" />
                          </span>
                        </Tooltip>
                      ) : (
                        <IconButton
                          aria-label={`Delete ${entry.pattern}`}
                          size="small"
                          disabled={!canManage}
                          onClick={() => setDeleteTarget(entry)}
                        >
                          <DeleteOutlinedIcon fontSize="small" />
                        </IconButton>
                      )}
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      </Paper>
      </ManagedSection>

      <Dialog open={addOpen && canManage} onClose={() => setAddOpen(false)} fullWidth maxWidth="sm">
        <DialogTitle>Add allowlist entries</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <TextField
              select
              label="Kind"
              value={kind}
              onChange={(event) => setKind(event.target.value as EgressAllowlistEntryKind)}
              fullWidth
            >
              <MenuItem value="Host">Host</MenuItem>
              <MenuItem value="PrivateHost">PrivateHost</MenuItem>
              <MenuItem value="IpAddress">IpAddress</MenuItem>
            </TextField>
            <TextField
              label="Patterns (one per line)"
              value={patternsRaw}
              onChange={(event) => setPatternsRaw(event.target.value)}
              multiline
              minRows={3}
              fullWidth
              placeholder={'api.example.com\nhooks.example.com'}
              helperText={
                kind === 'IpAddress'
                  ? 'An exact IP address; no range.'
                  : 'A host name, optionally starting with *. or **., or an IPv6 address in brackets; an optional :port. No scheme, path or spaces.'
              }
            />
            <TextField
              label="Note (optional)"
              value={note}
              onChange={(event) => setNote(event.target.value)}
              fullWidth
            />
            {addError ? <Alert severity="error">{addError}</Alert> : null}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setAddOpen(false)}>Cancel</Button>
          <Button variant="contained" onClick={handleAdd} disabled={addMutation.isPending || !canManage}>
            Add
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={deleteTarget !== null && canManage} onClose={() => setDeleteTarget(null)} maxWidth="xs" fullWidth>
        <DialogTitle>Remove allowlist entry</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Remove <strong>{deleteTarget?.pattern}</strong> from the egress allowlist? Outbound calls matching this
            pattern will be blocked again.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteTarget(null)}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            disabled={deleteMutation.isPending || !canManage}
            onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={noteTarget !== null && canManage} onClose={() => setNoteTarget(null)} maxWidth="xs" fullWidth>
        <DialogTitle>Edit note</DialogTitle>
        <DialogContent>
          <TextField
            label="Note"
            value={noteDraft}
            onChange={(event) => setNoteDraft(event.target.value)}
            fullWidth
            multiline
            minRows={2}
            autoFocus
            sx={{ mt: 1 }}
          />
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setNoteTarget(null)}>Cancel</Button>
          <Button
            variant="contained"
            disabled={noteMutation.isPending || !canManage}
            onClick={() =>
              noteTarget && noteMutation.mutate({ id: noteTarget.id, note: noteDraft.trim() || null })
            }
          >
            Save
          </Button>
        </DialogActions>
      </Dialog>

      <Snackbar
        open={actionError !== null}
        autoHideDuration={8000}
        onClose={() => setActionError(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="error" onClose={() => setActionError(null)} sx={{ width: '100%' }}>
          {actionError}
        </Alert>
      </Snackbar>
    </Box>
  )
}

function BlockedEgressTab({ canManage }: { canManage: boolean }) {
  const queryClient = useQueryClient()
  const [host, setHost] = useState('')
  const [reason, setReason] = useState('')
  const [subsystem, setSubsystem] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [activeFilter, setActiveFilter] = useState<BlockedEgressFilter>({})
  const [page, setPage] = useState(1)
  const [pageSize, setPageSize] = useState(25)
  const [exportError, setExportError] = useState<string | null>(null)
  const [unblockError, setUnblockError] = useState<string | null>(null)
  const [guardrail, setGuardrail] = useState<BlockedEgressEntryResponse | null>(null)

  const filter: BlockedEgressFilter = { ...activeFilter, page, pageSize }
  const query = useQuery({
    queryKey: queryKeys.egressBlocked(filter),
    queryFn: ({ signal }) => apiClient.egress.getBlocked(filter, signal),
    placeholderData: keepPreviousData,
  })

  const unblockMutation = useMutation({
    mutationFn: (body: UnblockEgressRequest) => apiClient.egress.unblock(body),
    onSuccess: async () => {
      setGuardrail(null)
      setUnblockError(null)
      await queryClient.invalidateQueries({ queryKey: ['admin', 'egress', 'blocked'] })
    },
    onError: (error: unknown) => {
      const apiError = error as { status?: number; message?: string }
      let message = apiError.message || 'Could not unblock this host.'
      if (apiError.status === 409 && !isFeatureManagedCode((error as { errorCode?: string }).errorCode)) {
        message =
          "This host is blocked by a plugin allowlist — grant it in the plugin's access panel, not the operator allowlist."
      }
      setGuardrail(null)
      setUnblockError(message)
    },
  })

  function applyFilter() {
    const next: BlockedEgressFilter = {}
    if (host.trim()) next.host = host.trim()
    if (reason.trim()) next.reason = reason.trim()
    if (subsystem.trim()) next.subsystem = subsystem.trim()
    if (from) next.fromUtc = new Date(`${from}T00:00:00`).toISOString()
    if (to) next.toUtc = new Date(`${to}T23:59:59`).toISOString()
    setActiveFilter(next)
    setPage(1)
  }

  function clearFilter() {
    setHost('')
    setReason('')
    setSubsystem('')
    setFrom('')
    setTo('')
    setActiveFilter({})
    setPage(1)
  }

  async function handleExport() {
    setExportError(null)
    try {
      await apiClient.egress.exportBlockedCsv(activeFilter)
    } catch (error) {
      setExportError(error instanceof Error ? error.message : 'Export failed.')
    }
  }

  function requestUnblock(entry: BlockedEgressEntryResponse) {
    if (classifyUnblock(entry.reason) === 'private') {
      setGuardrail(entry)
    } else {
      setUnblockError(null)
      unblockMutation.mutate({ blockedEgressEventId: entry.id })
    }
  }

  const data = query.data
  const entries = data?.entries ?? []
  const totalCount = data?.totalCount ?? 0

  return (
    <Box sx={{ mt: 2 }}>
      <Stack
        direction={{ xs: 'column', sm: 'row' }}
        spacing={1}
        sx={{ mb: 2, alignItems: { sm: 'flex-end' } }}
      >
        <TextField size="small" label="Host" value={host} onChange={(event) => setHost(event.target.value)} />
        <TextField size="small" label="Reason" value={reason} onChange={(event) => setReason(event.target.value)} />
        <TextField
          size="small"
          label="Subsystem"
          value={subsystem}
          onChange={(event) => setSubsystem(event.target.value)}
        />
        <TextField
          size="small"
          label="From date"
          type="date"
          value={from}
          onChange={(event) => setFrom(event.target.value)}
          slotProps={{ inputLabel: { shrink: true } }}
        />
        <TextField
          size="small"
          label="To date"
          type="date"
          value={to}
          onChange={(event) => setTo(event.target.value)}
          slotProps={{ inputLabel: { shrink: true } }}
        />
        <Button variant="contained" startIcon={<SearchIcon />} onClick={applyFilter}>
          Apply
        </Button>
        <Button variant="outlined" onClick={clearFilter}>
          Clear
        </Button>
        <Button variant="outlined" startIcon={<DownloadIcon />} onClick={handleExport}>
          Export CSV
        </Button>
      </Stack>
      {exportError ? (
        <Alert severity="error" sx={{ mb: 2 }}>
          {exportError}
        </Alert>
      ) : null}

      <Paper variant="outlined">
        <TableContainer>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Time (last seen)</TableCell>
                <TableCell>Host</TableCell>
                <TableCell>Port</TableCell>
                <TableCell>Reason</TableCell>
                <TableCell>Subsystem / Plugin</TableCell>
                <TableCell>Resolved IP</TableCell>
                <TableCell align="right">Count</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {query.isLoading && (
                <TableRow>
                  <TableCell colSpan={8} align="center">
                    Loading…
                  </TableCell>
                </TableRow>
              )}
              {!query.isLoading && entries.length === 0 && (
                <TableRow>
                  <TableCell colSpan={8} align="center">
                    No blocked egress events.
                  </TableCell>
                </TableRow>
              )}
              {entries.map((entry) => {
                const affordance = classifyUnblock(entry.reason)
                return (
                  <TableRow key={entry.id} hover>
                    <TableCell>
                      <Tooltip title={`First seen ${formatTimestamp(entry.firstSeenUtc, { variant: 'precise' })}`}>
                        <span><Timestamp value={entry.lastSeenUtc} /></span>
                      </Tooltip>
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace' }}>{entry.host}</TableCell>
                    <TableCell>{entry.port ?? '—'}</TableCell>
                    <TableCell>
                      <Chip size="small" variant="outlined" label={entry.reason} />
                    </TableCell>
                    <TableCell>
                      {entry.pluginTypeId ? (
                        <Stack spacing={0.25}>
                          <Typography variant="body2">plugin: {entry.pluginTypeId}</Typography>
                          {entry.pluginInstanceId ? (
                            <Typography variant="caption" color="textSecondary">
                              instance {entry.pluginInstanceId}
                            </Typography>
                          ) : null}
                        </Stack>
                      ) : (
                        <Stack spacing={0.25}>
                          <Typography variant="body2">{entry.subsystem}</Typography>
                          {entry.workflowExecutionId ? (
                            <Typography variant="caption" color="textSecondary">
                              last execution {entry.workflowExecutionId}
                            </Typography>
                          ) : null}
                        </Stack>
                      )}
                    </TableCell>
                    <TableCell sx={{ fontFamily: 'monospace' }}>{entry.resolvedIp ?? '—'}</TableCell>
                    <TableCell align="right">{entry.occurrenceCount}</TableCell>
                    <TableCell align="right">
                      {affordance === 'plugin' || affordance === 'not-fixable' ? (
                        <Stack spacing={0.25} sx={{ alignItems: 'flex-end' }}>
                          <Button size="small" disabled aria-label={`Unblock ${entry.host}`}>
                            Unblock
                          </Button>
                          <Typography variant="caption" color="textSecondary">
                            {affordance === 'plugin'
                              ? "Grant in the plugin's access panel"
                              : 'Not allowlist-fixable'}
                          </Typography>
                        </Stack>
                      ) : (
                        <Button
                          size="small"
                          disabled={!canManage}
                          aria-label={`Unblock ${entry.host}`}
                          onClick={() => requestUnblock(entry)}
                        >
                          Unblock
                        </Button>
                      )}
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
        <TablePagination
          rowsPerPageOptions={[10, 25, 50, 100]}
          component="div"
          count={totalCount}
          rowsPerPage={pageSize}
          page={page - 1}
          onPageChange={(_event, newPage) => setPage(newPage + 1)}
          onRowsPerPageChange={(event) => {
            setPageSize(Number.parseInt(event.target.value, 10))
            setPage(1)
          }}
        />
      </Paper>

      <Dialog open={guardrail !== null && canManage} onClose={() => setGuardrail(null)} maxWidth="xs" fullWidth>
        <DialogTitle>Unblock a private address?</DialogTitle>
        <DialogContent>
          <DialogContentText>
            <strong>{guardrail?.host}</strong> ({guardrail?.resolvedIp}) resolves to a private/internal address.
            Allowlisting it lets Reeve reach internal network resources — a common SSRF pivot. Only proceed if you
            trust this destination.
          </DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setGuardrail(null)}>Cancel</Button>
          <Button
            color="warning"
            variant="contained"
            disabled={unblockMutation.isPending || !canManage}
            onClick={() => guardrail && unblockMutation.mutate({ blockedEgressEventId: guardrail.id })}
          >
            Unblock anyway
          </Button>
        </DialogActions>
      </Dialog>

      <Snackbar
        open={unblockError !== null}
        autoHideDuration={8000}
        onClose={() => setUnblockError(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="error" onClose={() => setUnblockError(null)} sx={{ width: '100%' }}>
          {unblockError}
        </Alert>
      </Snackbar>
    </Box>
  )
}

export function NetworkEgressPage() {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const canView = permissions.includes('egress.view')
  const managed = useIsFeatureManaged(featureKeys.egress)
  const canManage = permissions.includes('egress.manage') && !managed
  const [tab, setTab] = useState<'allowlist' | 'blocked'>('allowlist')
  const queryClient = useQueryClient()

  const wasManaged = useRef(managed)
  useEffect(() => {
    if (managed && !wasManaged.current) void queryClient.invalidateQueries({ queryKey: ['admin', 'egress'] })
    wasManaged.current = managed
  }, [managed, queryClient])

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            Network egress is restricted
          </Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not have permission to view network egress controls.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Box sx={{ p: { xs: 2, md: 3 } }}>
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Network egress"
          subtitle="Which outbound hosts Reeve may reach, and the attempts that were blocked."
        />
      </Box>
      <Box role="status" aria-live="polite" sx={managed ? { mb: 2 } : undefined}>
        {managed ? <ManagedFeatureNotice /> : null}
      </Box>
      <Tabs value={tab} onChange={(_event, value) => setTab(value as 'allowlist' | 'blocked')}>
        <Tab label="Allowlist" value="allowlist" />
        <Tab label="Blocked" value="blocked" />
      </Tabs>
      {tab === 'allowlist' ? <AllowlistTab key={String(canManage)} canManage={canManage} managed={managed} /> : <BlockedEgressTab key={String(canManage)} canManage={canManage} />}
    </Box>
  )
}
