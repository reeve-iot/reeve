import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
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
import LaunchIcon from '@mui/icons-material/Launch'
import SyncIcon from '@mui/icons-material/Sync'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { ApiError } from '../../lib/http'
import { useCanViewIntegrations, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import type { AddPluginRepositoryRequest } from '../../contracts/generated/plugins'
import type { PluginRepositoryProvider } from '../../contracts/pluginRepositoryContracts'
import { PageTabs } from '../layout/PageTabs'
import { PLUGIN_TABS } from '../layout/pageTabsConfig'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'

const SLUG_PATTERN = /^[A-Za-z0-9._-]+\/[A-Za-z0-9._-]+$/

interface AddRepoDialogProps {
  open: boolean
  onClose: () => void
}

function AddRepoDialog({ open, onClose }: AddRepoDialogProps) {
  const [provider, setProvider] = useState<PluginRepositoryProvider>('GitHub')
  const [slug, setSlug] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [description, setDescription] = useState('')
  const [credentialId, setCredentialId] = useState('')
  const [validationError, setValidationError] = useState<string | null>(null)

  const credentialsQuery = useQuery({
    queryKey: queryKeys.repositoryCredentials,
    queryFn: ({ signal }) => apiClient.repositoryCredentials.list(signal),
  })
  const credentials = credentialsQuery.data ?? []
  const isOci = provider === 'Oci'

  const addMutation = useMutation({
    mutationFn: (req: AddPluginRepositoryRequest) => apiClient.pluginRepositories.add(req),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
      handleClose()
    },
  })

  function handleClose() {
    setProvider('GitHub')
    setSlug('')
    setDisplayName('')
    setDescription('')
    setCredentialId('')
    setValidationError(null)
    addMutation.reset()
    onClose()
  }

  function handleSubmit() {
    const trimmed = slug.trim()
    if (provider === 'GitHub' && !SLUG_PATTERN.test(trimmed)) {
      setValidationError('Slug must be in the form owner/repo.')
      return
    }
    setValidationError(null)
    addMutation.mutate({
      slug: trimmed,
      displayName: displayName.trim() || trimmed,
      description: description.trim() || null,
      provider,
      credentialId: credentialId || undefined,
    })
  }

  const errorMessage =
    addMutation.error instanceof ApiError ? addMutation.error.message : addMutation.error?.message

  return (
    <Dialog open={open} onClose={handleClose} fullWidth maxWidth="sm">
      <DialogTitle>Add plugin repository</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <TextField
            label="Source"
            select
            value={provider}
            onChange={(e) => setProvider(e.target.value as PluginRepositoryProvider)}
          >
            <MenuItem value="GitHub">GitHub releases</MenuItem>
            <MenuItem value="GitLab">GitLab releases</MenuItem>
            <MenuItem value="Oci">OCI registry</MenuItem>
          </TextField>
          <TextField
            label={isOci ? 'Registry reference' : provider === 'GitLab' ? 'Project (host/group/project)' : 'Slug (owner/repo)'}
            value={slug}
            onChange={(e) => setSlug(e.target.value)}
            placeholder={
              isOci
                ? 'ghcr.io/acme/plugin'
                : provider === 'GitLab'
                  ? 'gitlab.com/acme/reeve-foo'
                  : 'acme/reeve-foo'
            }
            required
            slotProps={{ htmlInput: { 'aria-label': 'plugin repository slug' } }}
            error={Boolean(validationError)}
            helperText={
              validationError ??
              (isOci
                ? 'OCI base reference (host/repository, no tag)'
                : provider === 'GitLab'
                  ? 'GitLab project as host/group/project'
                  : 'GitHub slug in the form owner/repo')
            }
          />
          <TextField
            label="Display name"
            value={displayName}
            onChange={(e) => setDisplayName(e.target.value)}
            placeholder="Defaults to the slug"
            slotProps={{ htmlInput: { 'aria-label': 'plugin repository display name' } }}
          />
          <TextField
            label="Description (optional)"
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            multiline
            minRows={2}
          />
          <TextField
            label="Credential (optional)"
            select
            value={credentialId}
            onChange={(e) => setCredentialId(e.target.value)}
            helperText="PAT / registry token for a private GitHub repo or OCI registry."
          >
            <MenuItem value="">
              <em>None (public)</em>
            </MenuItem>
            {credentials.map((c) => (
              <MenuItem key={c.id} value={c.id}>
                {c.label} ({c.host})
              </MenuItem>
            ))}
          </TextField>
          {errorMessage && (
            <Alert severity="error" role="alert">{errorMessage}</Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose} disabled={addMutation.isPending}>Cancel</Button>
        <Button onClick={handleSubmit} disabled={addMutation.isPending || !slug.trim()} variant="contained">
          {addMutation.isPending ? 'Adding...' : 'Add'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

export function PluginRepositoriesPage() {
  const navigate = useNavigate()
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const canView = useCanViewIntegrations()
  const customRepositoriesOn = useIsCapabilityOn('customRepositories')

  const reposQuery = useQuery({
    queryKey: queryKeys.pluginRepositories,
    queryFn: ({ signal }) => apiClient.pluginRepositories.list(signal),
    enabled: canView,
  })

  const [addOpen, setAddOpen] = useState(false)
  const [deleteId, setDeleteId] = useState<string | null>(null)
  const [syncError, setSyncError] = useState<{ id: string; message: string } | null>(null)

  const syncMutation = useMutation({
    mutationFn: (id: string) => apiClient.pluginRepositories.sync(id),
    onSuccess: () => {
      setSyncError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
    },
    onError: (err: Error, id) => {
      setSyncError({ id, message: err.message })
    },
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.pluginRepositories.remove(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.pluginRepositories })
      setDeleteId(null)
    },
  })

  if (!canView) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin repository management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role includes neither the integrations.view nor the integrations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (reposQuery.isLoading) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Box sx={{ display: 'flex', justifyContent: 'center' }}>
          <CircularProgress />
        </Box>
      </Box>
    )
  }

  if (reposQuery.error) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Plugin repositories are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{reposQuery.error.message}</Typography>
        </Alert>
      </Box>
    )
  }

  const repos = reposQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <PageTabs tabs={PLUGIN_TABS} ariaLabel="Plugins sections" />
      <Paper sx={{ p: 2, mb: 3, bgcolor: 'primary.lighter' }} variant="outlined">
        <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
          <Box>
            <Typography variant="subtitle1" sx={{ fontWeight: 600 }}>Browse the plugin marketplace</Typography>
            <Typography variant="body2" color="textSecondary">
              Search and install plugins across every registered repository.
            </Typography>
          </Box>
          <Button variant="contained" onClick={() => navigate('/app/admin/plugin-marketplace')}>
            Browse marketplace
          </Button>
        </Stack>
      </Paper>

      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Plugin repositories"
          subtitle="GitHub-backed sources for community plugins."
          help="Sync runs every 6 hours. A failed sync is tried again after 5 minutes."
          primaryAction={canManage ? (
            <Button
              variant="contained"
              startIcon={<AddIcon />}
              onClick={() => setAddOpen(true)}
              disabled={!customRepositoriesOn}
              title={customRepositoriesOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            >
              Add repository
            </Button>
          ) : undefined}
        />
      </Box>

      {!customRepositoriesOn && <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

      {syncError && (
        <Alert severity="error" sx={{ mb: 2 }} role="alert" onClose={() => setSyncError(null)}>
          {syncError.message}
        </Alert>
      )}

      {repos.length === 0 ? (
        <Paper sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body1" color="textSecondary" sx={{ mb: 1 }}>
            No plugin repositories yet.
          </Typography>
          <Typography variant="body2" color="textSecondary">
            Add a GitHub repository (in the form owner/repo) that publishes a reeve-plugin.json manifest.
          </Typography>
        </Paper>
      ) : (
        <TableContainer component={Paper}>
          <Table>
            <TableHead>
              <TableRow>
                <TableCell>Slug</TableCell>
                <TableCell>Display name</TableCell>
                <TableCell>Last sync</TableCell>
                <TableCell>Status</TableCell>
                <TableCell align="right">Actions</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {repos.map((repo) => {
                const statusChip = repo.lastSyncError
                  ? <Chip size="small" color="error" label="Error" />
                  : repo.lastSyncedAtUtc
                    ? <Chip size="small" color="success" label="OK" />
                    : <Chip size="small" label="Pending" />
                return (
                  <TableRow key={repo.id} hover>
                    <TableCell>
                      <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{repo.slug}</Typography>
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                        <Typography variant="body2">{repo.displayName}</Typography>
                        {repo.ownerIndexId && (
                          <Tooltip title="Managed by a resource index — edit the index instead of this repository.">
                            <Chip size="small" color="secondary" variant="outlined" label="Managed by index" />
                          </Tooltip>
                        )}
                      </Stack>
                      {repo.description && (
                        <Typography variant="caption" color="textSecondary">{repo.description}</Typography>
                      )}
                    </TableCell>
                    <TableCell><Timestamp value={repo.lastSyncedAtUtc} fallback="never" /></TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                        {statusChip}
                        {repo.lastSyncError && (
                          <Tooltip title={repo.lastSyncError}>
                            <Typography variant="caption" color="errorText" sx={{ maxWidth: 240, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                              {repo.lastSyncError}
                            </Typography>
                          </Tooltip>
                        )}
                      </Stack>
                    </TableCell>
                    <TableCell align="right">
                      <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}>
                        {canManage ? (
                          <Tooltip title="Sync now">
                            <span>
                              <IconButton
                                size="small"
                                aria-label={`sync ${repo.slug}`}
                                onClick={() => syncMutation.mutate(repo.id)}
                                disabled={syncMutation.isPending || (!customRepositoriesOn && !repo.ownerIndexId)}
                              >
                                <SyncIcon fontSize="small" />
                              </IconButton>
                            </span>
                          </Tooltip>
                        ) : null}
                        <Tooltip title="Open releases">
                          <IconButton
                            size="small"
                            onClick={() => navigate(`/app/admin/plugin-repositories/${repo.id}`)}
                            aria-label={`open ${repo.slug}`}
                          >
                            <LaunchIcon fontSize="small" />
                          </IconButton>
                        </Tooltip>
                        {canManage ? (
                          <Tooltip title={repo.ownerIndexId ? 'Managed by a resource index — remove it from the index instead' : 'Delete'}>
                            <span>
                              <IconButton
                                size="small"
                                color="error"
                                aria-label={`delete ${repo.slug}`}
                                disabled={Boolean(repo.ownerIndexId) || !customRepositoriesOn}
                                onClick={() => setDeleteId(repo.id)}
                              >
                                <DeleteIcon fontSize="small" />
                              </IconButton>
                            </span>
                          </Tooltip>
                        ) : null}
                      </Stack>
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      {canManage ? <AddRepoDialog open={addOpen} onClose={() => setAddOpen(false)} /> : null}

      <Dialog open={Boolean(deleteId)} onClose={() => setDeleteId(null)}>
        <DialogTitle>Remove plugin repository?</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            Already-installed plugins will continue to run. The cached release metadata is removed, and the
            auto-update subscriptions that follow this repository are retired, parked approvals included.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteId(null)} disabled={deleteMutation.isPending}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            disabled={deleteMutation.isPending}
            onClick={() => deleteId && deleteMutation.mutate(deleteId)}
          >
            {deleteMutation.isPending ? 'Removing...' : 'Remove'}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
