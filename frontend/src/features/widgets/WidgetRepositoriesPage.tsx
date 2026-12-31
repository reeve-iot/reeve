import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import IconButton from '@mui/material/IconButton'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Switch from '@mui/material/Switch'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import SyncIcon from '@mui/icons-material/Sync'
import { apiClient } from '../../lib/api'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { useIsCapabilityOn } from '../auth/authStore'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { WidgetRepositorySource, WidgetTrustLevel } from '../../contracts/widgetContracts'
import type { AddWidgetRepositoryRequest } from '../../contracts/generated/dashboards'
import { PageHeader } from '../../components/PageHeader'
import { PageTabs } from '../layout/PageTabs'
import { WIDGET_TABS } from '../layout/pageTabsConfig'
import { Timestamp } from '../../lib/Timestamp'
import { REPOSITORY_TRUST_LABELS, repositoryTrustColor, repositoryTrustLabel } from '../../components/repositoryTrust'

const SYNC_STATUS_COLORS: Record<string, 'success' | 'error' | 'warning'> = {
  Success: 'success',
  Error: 'error',
  InProgress: 'warning',
}

interface AddRepoDialogProps {
  open: boolean
  onClose: () => void
}

function AddRepoDialog({ open, onClose }: AddRepoDialogProps) {
  const [provider, setProvider] = useState<WidgetRepositorySource>('Oci')
  const [name, setName] = useState('')
  const [url, setUrl] = useState('')
  const [trustLevel, setTrustLevel] = useState<WidgetTrustLevel>('Community')
  const [credentialId, setCredentialId] = useState('')
  const isOci = provider === 'Oci'

  const credentialsQuery = useQuery({
    queryKey: queryKeys.repositoryCredentials,
    queryFn: ({ signal }) => apiClient.repositoryCredentials.list(signal),
  })
  const credentials = credentialsQuery.data ?? []

  const addMutation = useMutation({
    mutationFn: (req: AddWidgetRepositoryRequest) => apiClient.widgets.addRepository(req),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetRepositories })
      handleClose()
    },
  })

  function handleClose() {
    setProvider('Oci')
    setName('')
    setUrl('')
    setTrustLevel('Community')
    setCredentialId('')
    addMutation.reset()
    onClose()
  }

  function handleSubmit() {
    addMutation.mutate({
      name,
      url,
      branch: 'main',
      trustLevel,
      credentialId: credentialId || undefined,
      provider,
    })
  }

  const isValid = name.trim() !== '' && url.trim() !== ''

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="sm" fullWidth>
      <DialogTitle>Add widget repository</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <FormControl fullWidth>
            <InputLabel>Source</InputLabel>
            <Select
              value={provider}
              label="Source"
              onChange={(e) => setProvider(e.target.value as WidgetRepositorySource)}
            >
              <MenuItem value="Oci">OCI registry (tar artifact)</MenuItem>
              <MenuItem value="Release">Release (GitHub/GitLab tar asset)</MenuItem>
            </Select>
          </FormControl>
          <TextField
            label="Name"
            required
            fullWidth
            value={name}
            onChange={(e) => setName(e.target.value)}
          />
          <TextField
            label={isOci ? 'Registry reference' : 'URL'}
            required
            fullWidth
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder={isOci ? 'ghcr.io/acme/widget' : 'https://github.com/owner/repo'}
            helperText={isOci ? 'OCI base reference (host/repository, no tag)' : undefined}
          />
          <FormControl fullWidth>
            <InputLabel>Trust level</InputLabel>
            <Select
              value={trustLevel}
              label="Trust level"
              onChange={(e) => setTrustLevel(e.target.value as WidgetTrustLevel)}
            >
              <MenuItem value="Verified">{REPOSITORY_TRUST_LABELS.Verified}</MenuItem>
              <MenuItem value="Community">{REPOSITORY_TRUST_LABELS.Community}</MenuItem>
              <MenuItem value="Local">{REPOSITORY_TRUST_LABELS.Local}</MenuItem>
            </Select>
          </FormControl>
          <FormControl fullWidth>
            <InputLabel>Credential (optional)</InputLabel>
            <Select
              value={credentialId}
              label="Credential (optional)"
              onChange={(e) => setCredentialId(e.target.value)}
            >
              <MenuItem value="">
                <em>None (public)</em>
              </MenuItem>
              {credentials.map((c) => (
                <MenuItem key={c.id} value={c.id}>
                  {c.label} ({c.host})
                </MenuItem>
              ))}
            </Select>
          </FormControl>
          {addMutation.isError && (
            <Alert severity="error">
              {(addMutation.error as Error).message ?? 'Failed to add repository'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose}>Cancel</Button>
        <Button
          variant="contained"
          onClick={handleSubmit}
          disabled={!isValid || addMutation.isPending}
        >
          {addMutation.isPending ? 'Adding…' : 'Add'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

interface DeleteConfirmDialogProps {
  repoName: string
  onConfirm: () => void
  onCancel: () => void
  isPending: boolean
  error: Error | null
}

function DeleteConfirmDialog({ repoName, onConfirm, onCancel, isPending, error }: DeleteConfirmDialogProps) {
  return (
    <Dialog open onClose={onCancel} maxWidth="xs" fullWidth>
      <DialogTitle>Delete repository</DialogTitle>
      <DialogContent>
        <Typography>
          Are you sure you want to delete <strong>{repoName}</strong>? This cannot be undone.
        </Typography>
        {error && (
          <Alert severity="error" sx={{ mt: 2 }}>
            {error.message}
          </Alert>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onCancel} disabled={isPending}>Cancel</Button>
        <Button variant="contained" color="error" onClick={onConfirm} disabled={isPending}>
          {isPending ? 'Deleting…' : 'Delete'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

export function WidgetRepositoriesPage() {
  const customRepositoriesOn = useIsCapabilityOn('customRepositories')
  const [addOpen, setAddOpen] = useState(false)
  const [deleteTarget, setDeleteTarget] = useState<{ id: string; name: string } | null>(null)
  const [syncingIds, setSyncingIds] = useState<Set<string>>(new Set())

  const reposQuery = useQuery({
    queryKey: queryKeys.widgetRepositories,
    queryFn: ({ signal }) => apiClient.widgets.getRepositories(signal),
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.widgets.deleteRepository(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetRepositories })
      setDeleteTarget(null)
    },
  })

  const toggleMutation = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiClient.widgets.updateRepository(id, { enabled }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetRepositories })
    },
  })

  async function handleSync(id: string) {
    setSyncingIds((prev) => new Set(prev).add(id))
    try {
      await apiClient.widgets.syncRepository(id)
      void queryClient.invalidateQueries({ queryKey: queryKeys.widgetRepositories })
    } finally {
      setSyncingIds((prev) => {
        const next = new Set(prev)
        next.delete(id)
        return next
      })
    }
  }

  const repos = reposQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={WIDGET_TABS} ariaLabel="Widgets sections" />
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="Widget repositories"
          subtitle="Sources the widget catalog and gallery are fetched from."
          primaryAction={
            <Button
              variant="contained"
              startIcon={<AddIcon />}
              onClick={() => setAddOpen(true)}
              disabled={!customRepositoriesOn}
              title={customRepositoriesOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            >
              Add repository
            </Button>
          }
        />
      </Box>

      {!customRepositoriesOn && <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

      {reposQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          {(reposQuery.error as Error).message ?? 'Failed to load repositories'}
        </Alert>
      )}

      <TableContainer component={Paper} variant="outlined">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>Name</TableCell>
              <TableCell>URL / Branch</TableCell>
              <TableCell>Trust</TableCell>
              <TableCell>Status</TableCell>
              <TableCell>Last fetched</TableCell>
              <TableCell>Enabled</TableCell>
              <TableCell align="right">Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {reposQuery.isLoading && (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 4 }}>
                  <CircularProgress size={24} />
                </TableCell>
              </TableRow>
            )}
            {!reposQuery.isLoading && repos.length === 0 && (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 4 }}>
                  <Typography variant="body2" color="textSecondary">
                    No repositories configured
                  </Typography>
                </TableCell>
              </TableRow>
            )}
            {repos.map((repo) => (
              <TableRow key={repo.id}>
                <TableCell>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>
                      {repo.name}
                    </Typography>
                    {repo.ownerIndexId && (
                      <Tooltip title="Managed by a resource index — edit the index instead of this repository.">
                        <Chip size="small" color="secondary" variant="outlined" label="Managed by index" />
                      </Tooltip>
                    )}
                  </Stack>
                </TableCell>
                <TableCell>
                  <Typography variant="body2" sx={{ fontFamily: 'monospace', fontSize: '0.8rem' }}>
                    {repo.url}
                  </Typography>
                  <Typography variant="caption" color="textSecondary">
                    {repo.branch}
                  </Typography>
                </TableCell>
                <TableCell>
                  <Chip
                    label={repositoryTrustLabel(repo.trustLevel)}
                    color={repositoryTrustColor(repo.trustLevel)}
                    size="small"
                  />
                </TableCell>
                <TableCell>
                  <Chip
                    label={repo.lastFetchedUtc ? repo.lastSyncStatus : 'Never fetched'}
                    color={repo.lastFetchedUtc ? (SYNC_STATUS_COLORS[repo.lastSyncStatus] ?? 'default') : 'default'}
                    size="small"
                  />
                  {repo.lastSyncError && (
                    <Tooltip title={repo.lastSyncError}>
                      <Typography variant="caption" color="errorText" sx={{ display: 'block', mt: 0.5 }}>
                        Error details
                      </Typography>
                    </Tooltip>
                  )}
                </TableCell>
                <TableCell>
                  <Typography variant="body2">
                    <Timestamp value={repo.lastFetchedUtc} />
                  </Typography>
                </TableCell>
                <TableCell>
                  <Switch
                    checked={repo.enabled}
                    size="small"
                    onChange={(e) => toggleMutation.mutate({ id: repo.id, enabled: e.target.checked })}
                    disabled={toggleMutation.isPending || Boolean(repo.ownerIndexId) || !customRepositoriesOn}
                  />
                </TableCell>
                <TableCell align="right">
                  <Stack direction="row" spacing={0.5} sx={{ justifyContent: "flex-end" }}>
                    <Tooltip title="Sync now">
                      <span>
                        <IconButton
                          size="small"
                          aria-label={`Sync now ${repo.name}`}
                          onClick={() => void handleSync(repo.id)}
                          disabled={syncingIds.has(repo.id) || (!customRepositoriesOn && !repo.ownerIndexId)}
                        >
                          {syncingIds.has(repo.id) ? (
                            <CircularProgress size={16} />
                          ) : (
                            <SyncIcon fontSize="small" />
                          )}
                        </IconButton>
                      </span>
                    </Tooltip>
                    <Tooltip title={repo.ownerIndexId ? 'Managed by a resource index — remove it from the index instead' : 'Delete'}>
                      <span>
                        <IconButton
                          size="small"
                          color="error"
                          aria-label={`Delete ${repo.name}`}
                          disabled={Boolean(repo.ownerIndexId) || !customRepositoriesOn}
                          onClick={() => setDeleteTarget({ id: repo.id, name: repo.name })}
                        >
                          <DeleteIcon fontSize="small" />
                        </IconButton>
                      </span>
                    </Tooltip>
                  </Stack>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>

      <AddRepoDialog open={addOpen} onClose={() => setAddOpen(false)} />

      {deleteTarget && (
        <DeleteConfirmDialog
          repoName={deleteTarget.name}
          onConfirm={() => deleteMutation.mutate(deleteTarget.id)}
          onCancel={() => {
            deleteMutation.reset()
            setDeleteTarget(null)
          }}
          isPending={deleteMutation.isPending}
          error={deleteMutation.error}
        />
      )}
    </Box>
  )
}
