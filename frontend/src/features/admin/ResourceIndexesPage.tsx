import { useState } from 'react'
import {
  Alert,
  Box,
  Button,
  Chip,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Divider,
  IconButton,
  MenuItem,
  Paper,
  Stack,
  Table,
  TableBody,
  TableCell,
  TableContainer,
  TableHead,
  TableRow,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import SyncIcon from '@mui/icons-material/Sync'
import { useMutation, useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { ApiError } from '../../lib/http'
import type {
  AddResourceIndexRequest,
  ResourceIndex,
  UpdateResourceIndexRequest,
} from '../../contracts/generated/dashboards'
import { createRepositoryCredentialRequestSchema, type RepositoryCredential } from '../../contracts/generated/plugins'
import { PageHeader } from '../../components/PageHeader'
import { ManagedFeatureNotice } from '../../components/ManagedFeatureNotice'
import { ManagedSection, ManagedSwitch } from '../../components/ManagedSection'
import { useCanManageIntegrations, useIsCapabilityOn, useIsFeatureManaged } from '../auth/authStore'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { featureKeys } from '../../contracts/featureKeys'

function AddIndexDialog({
  open,
  onClose,
  credentials,
}: {
  open: boolean
  onClose: () => void
  credentials: RepositoryCredential[]
}) {
  const [name, setName] = useState('')
  const [url, setUrl] = useState('')
  const [branch, setBranch] = useState('master')
  const [priority, setPriority] = useState('0')
  const [credentialId, setCredentialId] = useState('')

  const addMutation = useMutation({
    mutationFn: (req: AddResourceIndexRequest) => apiClient.resourceIndexes.addIndex(req),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.resourceIndexes })
      handleClose()
    },
  })

  function handleClose() {
    setName('')
    setUrl('')
    setBranch('master')
    setPriority('0')
    setCredentialId('')
    addMutation.reset()
    onClose()
  }

  const isValid = name.trim() !== '' && url.trim() !== ''

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="sm" fullWidth>
      <DialogTitle>Add publisher index</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <TextField
            label="Name"
            value={name}
            onChange={(e) => setName(e.target.value)}
            fullWidth
            required
          />
          <TextField
            label="Index URL"
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder="https://github.com/acme/index/raw/master/index.json"
            fullWidth
            required
          />
          <TextField label="Branch" value={branch} onChange={(e) => setBranch(e.target.value)} fullWidth />
          <TextField
            label="Priority"
            type="number"
            value={priority}
            onChange={(e) => setPriority(e.target.value)}
            helperText="Higher priority wins when two indexes provide the same resource."
            fullWidth
          />
          <TextField
            label="Credential"
            select
            value={credentialId}
            onChange={(e) => setCredentialId(e.target.value)}
            helperText="Optional PAT used for private repositories and OCI in this index."
            fullWidth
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
          {addMutation.isError && (
            <Alert severity="error">
              {addMutation.error instanceof ApiError ? addMutation.error.message : 'Failed to add index'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose}>Cancel</Button>
        <Button
          variant="contained"
          disabled={!isValid || addMutation.isPending}
          onClick={() =>
            addMutation.mutate({
              name: name.trim(),
              url: url.trim(),
              branch: branch.trim() || undefined,
              priority: Number.parseInt(priority, 10) || 0,
              credentialId: credentialId || undefined,
            })
          }
        >
          Add
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function EditIndexDialog({
  index,
  open,
  onClose,
  credentials,
}: {
  index: ResourceIndex | null
  open: boolean
  onClose: () => void
  credentials: RepositoryCredential[]
}) {
  const [name, setName] = useState('')
  const [url, setUrl] = useState('')
  const [branch, setBranch] = useState('main')
  const [priority, setPriority] = useState('0')
  const [credentialId, setCredentialId] = useState('')
  const [populatedFor, setPopulatedFor] = useState<string | null>(null)

  if (index && index.id !== populatedFor) {
    setPopulatedFor(index.id)
    setName(index.name)
    setUrl(index.url)
    setBranch(index.branch)
    setPriority(String(index.priority))
    setCredentialId(index.credentialId ?? '')
  }

  const updateMutation = useMutation({
    mutationFn: (req: UpdateResourceIndexRequest) =>
      apiClient.resourceIndexes.updateIndex(index!.id, req),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.resourceIndexes })
      onClose()
    },
  })

  const isValid = name.trim() !== '' && url.trim() !== ''

  function handleSave() {
    const hadCredential = Boolean(index?.credentialId)
    const req: UpdateResourceIndexRequest = {
      name: name.trim(),
      url: url.trim(),
      branch: branch.trim() || undefined,
      priority: Number.parseInt(priority, 10) || 0,
    }
    if (credentialId) {
      req.credentialId = credentialId
    } else if (hadCredential) {
      req.clearCredential = true
    }
    updateMutation.mutate(req)
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Edit publisher index</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <TextField
            label="Name"
            value={name}
            onChange={(e) => setName(e.target.value)}
            fullWidth
            required
          />
          <TextField
            label="Index URL"
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder="https://github.com/acme/index/raw/master/index.json"
            fullWidth
            required
          />
          <TextField label="Branch" value={branch} onChange={(e) => setBranch(e.target.value)} fullWidth />
          <TextField
            label="Priority"
            type="number"
            value={priority}
            onChange={(e) => setPriority(e.target.value)}
            helperText="Higher priority wins when two indexes provide the same resource."
            fullWidth
          />
          <TextField
            label="Credential"
            select
            value={credentialId}
            onChange={(e) => setCredentialId(e.target.value)}
            helperText="Optional PAT used for private repositories and OCI in this index."
            fullWidth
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
          {updateMutation.isError && (
            <Alert severity="error">
              {updateMutation.error instanceof ApiError ? updateMutation.error.message : 'Failed to update index'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancel</Button>
        <Button
          variant="contained"
          disabled={!isValid || updateMutation.isPending || !index}
          onClick={handleSave}
        >
          Save
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function AddCredentialDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const [host, setHost] = useState('')
  const [label, setLabel] = useState('')
  const [token, setToken] = useState('')
  const request = { host: host.trim(), label: label.trim(), token }

  const addMutation = useMutation({
    mutationFn: () => apiClient.repositoryCredentials.create(request),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.repositoryCredentials })
      handleClose()
    },
  })

  function handleClose() {
    setHost('')
    setLabel('')
    setToken('')
    addMutation.reset()
    onClose()
  }

  const hostIsValid = createRepositoryCredentialRequestSchema.shape.host.safeParse(request.host).success
  const isValid = createRepositoryCredentialRequestSchema.safeParse(request).success

  return (
    <Dialog open={open} onClose={handleClose} maxWidth="sm" fullWidth>
      <DialogTitle>Add repository credential</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ mt: 1 }}>
          <TextField
            label="Host"
            value={host}
            onChange={(e) => setHost(e.target.value)}
            placeholder="github.com"
            error={host.trim() !== '' && !hostIsValid}
            helperText={
              host.trim() !== '' && !hostIsValid
                ? 'Enter a host, a host and port, or an http(s) URL with no path (e.g. gitlab.example.org:8443).'
                : 'Host of the repositories and indexes this token is for (e.g. github.com, gitlab.example.org:8443). It can be attached only to a repository or index on this host; github.com and its API, raw and codeload hosts count as one, and such a token can also be attached to ghcr.io.'
            }
            fullWidth
            required
          />
          <TextField
            label="Label"
            value={label}
            onChange={(e) => setLabel(e.target.value)}
            placeholder="Acme private repos"
            fullWidth
            required
          />
          <TextField
            label="Token"
            type="password"
            value={token}
            onChange={(e) => setToken(e.target.value)}
            helperText="Personal access token. Stored encrypted and never shown again."
            fullWidth
            required
          />
          {addMutation.isError && (
            <Alert severity="error">
              {addMutation.error instanceof ApiError ? addMutation.error.message : 'Failed to add credential'}
            </Alert>
          )}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={handleClose}>Cancel</Button>
        <Button
          variant="contained"
          disabled={!isValid || addMutation.isPending}
          onClick={() => addMutation.mutate()}
        >
          Add
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function RepositoryCredentialsSection({
  credentials,
  isError,
}: {
  credentials: RepositoryCredential[]
  isError: boolean
}) {
  const customRepositoriesOn = useIsCapabilityOn('customRepositories')
  const [addOpen, setAddOpen] = useState(false)
  const [deleteTarget, setDeleteTarget] = useState<RepositoryCredential | null>(null)

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.repositoryCredentials.remove(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.repositoryCredentials })
      setDeleteTarget(null)
    },
  })

  return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="h6">Repository credentials</Typography>
          <Typography variant="body2" color="textSecondary">
            Personal access tokens for private repositories and OCI registries. One credential can
            authorize an index plus every repository it points at.
          </Typography>
        </Box>
        <Button
          variant="outlined"
          onClick={() => setAddOpen(true)}
          disabled={!customRepositoriesOn}
          title={customRepositoriesOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
        >
          Add credential
        </Button>
      </Box>

      {!customRepositoriesOn && <CapabilitySwitchedOffNotice sx={{ mb: 2 }} />}

      {isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          Failed to load credentials
        </Alert>
      )}

      <TableContainer component={Paper} variant="outlined">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>Label</TableCell>
              <TableCell>Host</TableCell>
              <TableCell align="right">Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {credentials.length === 0 && (
              <TableRow>
                <TableCell colSpan={3} align="center" sx={{ py: 4 }}>
                  <Typography variant="body2" color="textSecondary">
                    No credentials stored
                  </Typography>
                </TableCell>
              </TableRow>
            )}
            {credentials.map((c) => (
              <TableRow key={c.id}>
                <TableCell>{c.label}</TableCell>
                <TableCell>{c.host}</TableCell>
                <TableCell align="right">
                  <Tooltip title={customRepositoriesOn ? 'Delete' : CAPABILITY_SWITCHED_OFF_TITLE}>
                    <span>
                      <IconButton size="small" onClick={() => setDeleteTarget(c)} aria-label="delete credential" disabled={!customRepositoriesOn}>
                        <DeleteIcon fontSize="small" />
                      </IconButton>
                    </span>
                  </Tooltip>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>

      <AddCredentialDialog open={addOpen} onClose={() => setAddOpen(false)} />

      <Dialog open={deleteTarget !== null} onClose={() => setDeleteTarget(null)}>
        <DialogTitle>Delete credential</DialogTitle>
        <DialogContent>
          <Typography>
            Are you sure you want to delete <strong>{deleteTarget?.label}</strong>? Indexes and
            repositories using it will fall back to anonymous access.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => {
              setDeleteTarget(null)
              deleteMutation.reset()
            }}
          >
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={deleteMutation.isPending}
            onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}

export function ResourceIndexesPage() {
  const managed = useIsFeatureManaged(featureKeys.indexes)
  const canManage = useCanManageIntegrations()
  const [addOpen, setAddOpen] = useState(false)
  const [editTarget, setEditTarget] = useState<ResourceIndex | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<{ id: string; name: string } | null>(null)
  const [syncingIds, setSyncingIds] = useState<Set<string>>(new Set())

  const indexesQuery = useQuery({
    queryKey: queryKeys.resourceIndexes,
    queryFn: ({ signal }) => apiClient.resourceIndexes.getIndexes(signal),
  })

  const credentialsQuery = useQuery({
    queryKey: queryKeys.repositoryCredentials,
    queryFn: ({ signal }) => apiClient.repositoryCredentials.list(signal),
    enabled: canManage,
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.resourceIndexes.deleteIndex(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.resourceIndexes })
      setDeleteTarget(null)
    },
  })

  const toggleMutation = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiClient.resourceIndexes.updateIndex(id, { enabled }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.resourceIndexes })
    },
  })

  async function handleSync(id: string) {
    setSyncingIds((prev) => new Set(prev).add(id))
    try {
      await apiClient.resourceIndexes.syncIndex(id)
      void queryClient.invalidateQueries({ queryKey: queryKeys.resourceIndexes })
    } finally {
      setSyncingIds((prev) => {
        const next = new Set(prev)
        next.delete(id)
        return next
      })
    }
  }

  const indexes = indexesQuery.data ?? []
  const credentials = credentialsQuery.data ?? []

  return (
    <Box sx={{ p: 3 }}>
      <Box sx={{ mb: 2 }}>
        <PageHeader
          title="Publisher indexes"
          subtitle="One publisher's list of plugins, widgets and blueprints."
          help="Index entries take precedence over the same resource added standalone."
          primaryAction={
            managed || !canManage ? undefined : (
              <Button variant="contained" onClick={() => setAddOpen(true)}>
                Add index
              </Button>
            )
          }
        />
      </Box>

      {managed && <ManagedFeatureNotice sx={{ mb: 2 }} />}

      {indexesQuery.isError && (
        <Alert severity="error" sx={{ mb: 2 }}>
          Failed to load indexes
        </Alert>
      )}

      <ManagedSection managed={managed}>
      <TableContainer component={Paper} variant="outlined">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>Name</TableCell>
              <TableCell>URL</TableCell>
              <TableCell align="right">Priority</TableCell>
              <TableCell align="right">Entries</TableCell>
              <TableCell>Last sync</TableCell>
              <TableCell>Enabled</TableCell>
              {canManage ? <TableCell align="right">Actions</TableCell> : null}
            </TableRow>
          </TableHead>
          <TableBody>
            {indexesQuery.isLoading && (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 4 }}>
                  <CircularProgress size={24} />
                </TableCell>
              </TableRow>
            )}
            {!indexesQuery.isLoading && indexes.length === 0 && (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 4 }}>
                  <Typography variant="body2" color="textSecondary">
                    No indexes configured
                  </Typography>
                </TableCell>
              </TableRow>
            )}
            {indexes.map((index) => (
              <TableRow key={index.id}>
                <TableCell>{index.name}</TableCell>
                <TableCell sx={{ maxWidth: 320, overflow: 'hidden', textOverflow: 'ellipsis' }}>
                  {index.url}
                </TableCell>
                <TableCell align="right">{index.priority}</TableCell>
                <TableCell align="right">{index.entryCount}</TableCell>
                <TableCell>
                  {index.lastSyncError ? (
                    <Tooltip title={index.lastSyncError}>
                      <Chip size="small" color="error" label="Error" />
                    </Tooltip>
                  ) : index.lastSyncedAtUtc ? (
                    <Chip size="small" color="success" label="OK" />
                  ) : (
                    <Chip size="small" label="Never" />
                  )}
                </TableCell>
                <TableCell>
                  <ManagedSwitch
                    disabled={!canManage}
                    checked={index.enabled}
                    onChange={(e) => toggleMutation.mutate({ id: index.id, enabled: e.target.checked })}
                  />
                </TableCell>
                {canManage ? (
                  <TableCell align="right">
                    <Tooltip title="Sync now">
                      <span>
                        <IconButton
                          size="small"
                          disabled={syncingIds.has(index.id)}
                          onClick={() => void handleSync(index.id)}
                          aria-label="sync now"
                        >
                          {syncingIds.has(index.id) ? <CircularProgress size={16} /> : <SyncIcon fontSize="small" />}
                        </IconButton>
                      </span>
                    </Tooltip>
                    {managed ? null : (
                      <>
                        <Tooltip title="Edit">
                          <IconButton size="small" onClick={() => setEditTarget(index)} aria-label="edit">
                            <EditIcon fontSize="small" />
                          </IconButton>
                        </Tooltip>
                        <Tooltip title="Delete">
                          <IconButton
                            size="small"
                            onClick={() => setDeleteTarget({ id: index.id, name: index.name })}
                            aria-label="delete"
                          >
                            <DeleteIcon fontSize="small" />
                          </IconButton>
                        </Tooltip>
                      </>
                    )}
                  </TableCell>
                ) : null}
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>
      </ManagedSection>

      {canManage ? (
        <>
          <Divider sx={{ my: 4 }} />
          <RepositoryCredentialsSection credentials={credentials} isError={credentialsQuery.isError} />

          <AddIndexDialog open={addOpen} onClose={() => setAddOpen(false)} credentials={credentials} />

          <EditIndexDialog
            index={editTarget}
            open={editTarget !== null}
            onClose={() => setEditTarget(null)}
            credentials={credentials}
          />
        </>
      ) : null}

      <Dialog open={deleteTarget !== null} onClose={() => setDeleteTarget(null)}>
        <DialogTitle>Delete index</DialogTitle>
        <DialogContent>
          <Typography>
            Are you sure you want to delete <strong>{deleteTarget?.name}</strong>? Its resources will no longer
            be offered. Installed widgets stay, and so do their repositories.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => {
              setDeleteTarget(null)
              deleteMutation.reset()
            }}
          >
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={deleteMutation.isPending}
            onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
