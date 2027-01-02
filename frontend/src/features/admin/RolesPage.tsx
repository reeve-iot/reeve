import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { InfoCallout } from '../../components/InfoCallout'
import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogContentText from '@mui/material/DialogContentText'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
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
import EditIcon from '@mui/icons-material/Edit'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormLabel from '@mui/material/FormLabel'
import FormControl from '@mui/material/FormControl'

import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryKeys } from '../../lib/queryKeys'
import { useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { PageTabs } from '../layout/PageTabs'
import { ACCESS_TABS } from '../layout/pageTabsConfig'
import { pluralize } from '../../lib/plural'
import { useSeedQuery, writeRow } from '../../lib/useSeedQuery'
import { queryClient } from '../../lib/queryClient'
import { RetryButton } from '../../components/RetryButton'

interface RoleFormData {
  id?: string
  name: string
  description: string
  permissionCodes: string[]
}

export function RolesPage() {
  const permissions = usePermissions()
  const canManageRoles = permissions.includes('roles.manage')
  const usersOn = useIsCapabilityOn('userManagement')

  const rolesQuery = useSeedQuery({ queryKey: queryKeys.roles, queryFn: ({ signal }) => apiClient.admin.getRoles(signal) })
  const permissionsQuery = useQuery({ queryKey: queryKeys.permissions, queryFn: ({ signal }) => apiClient.admin.getPermissions(signal) })

  const [isDialogOpen, setIsDialogOpen] = useState(false)
  const [isDeleteDialogOpen, setIsDeleteDialogOpen] = useState(false)
  const [editingRole, setEditingRole] = useState<RoleFormData | null>(null)
  const [roleToDelete, setRoleToDelete] = useState<{ id: string; name: string } | null>(null)

  const [formData, setFormData] = useState<RoleFormData>({
    name: '',
    description: '',
    permissionCodes: [],
  })

  const rolePresets = [
    {
      id: 'readonly-viewer',
      name: 'Read-only Viewer',
      description: 'Can view rooms, devices, and shared dashboards. No control permissions.',
      permissionCodes: ['rooms.view', 'devices.view', 'dashboards.view'],
    },
    {
      id: 'family-member',
      name: 'Family Member',
      description: 'Can view and control devices, run scenes, view dashboards, and see the household\'s geofences and shared locations.',
      permissionCodes: ['rooms.view', 'devices.view', 'devices.control', 'scenes.control', 'dashboards.view', 'dashboards.edit', 'geofences.view', 'locations.view'],
    },
    {
      id: 'power-user',
      name: 'Power User',
      description: 'Can manage automations, dashboards, and utilities in addition to Family Member permissions.',
      permissionCodes: ['rooms.view', 'devices.view', 'devices.control', 'scenes.manage', 'scenes.control', 'automations.manage', 'geofences.view', 'geofences.manage', 'locations.view', 'dashboards.view', 'dashboards.edit', 'dashboards.manage', 'utility.view', 'utility.manage'],
    },
    {
      id: 'guest',
      name: 'Guest',
      description: 'Limited access: can view and control specific devices. Typically used with time windows.',
      permissionCodes: ['devices.view', 'devices.control'],
    },
  ]

  const applyPreset = (preset: typeof rolePresets[0]) => {
    setFormData({
      ...formData,
      permissionCodes: preset.permissionCodes,
    })
  }

  const createRoleMutation = useMutation({
    mutationFn: apiClient.admin.createRole,
    onSuccess: () => {
      setIsDialogOpen(false)
      resetForm()
    },
  })

  const updateRoleMutation = useMutation({
    mutationFn: (data: RoleFormData) => apiClient.admin.updateRole(data.id!, {
      name: data.name,
      description: data.description,
      permissionCodes: data.permissionCodes,
    }),
    onSuccess: (saved) => {
      writeRow(queryClient, queryKeys.roles, saved)
      setIsDialogOpen(false)
      resetForm()
    },
  })

  const [deleteRoleError, setDeleteRoleError] = useState<string | null>(null)

  const deleteRoleMutation = useMutation({
    mutationFn: apiClient.admin.deleteRole,
    onSuccess: () => {
      setIsDeleteDialogOpen(false)
      setRoleToDelete(null)
      setDeleteRoleError(null)
    },
    onError: (error: unknown) => {
      const detail = error instanceof ApiError ? error.message : 'Failed to delete role.'
      setDeleteRoleError(detail)
    },
  })

  const resetForm = () => {
    setFormData({ name: '', description: '', permissionCodes: [] })
    setEditingRole(null)
  }

  const handleEdit = (role: { id: string; name: string; description: string; permissionCodes: string[] }) => {
    const data = {
      id: role.id,
      name: role.name,
      description: role.description,
      permissionCodes: role.permissionCodes,
    }
    setEditingRole(data)
    setFormData(data)
    setIsDialogOpen(true)
  }

  const handleCreate = () => {
    resetForm()
    setIsDialogOpen(true)
  }

  const handleSubmit = (e: React.SubmitEvent) => {
    e.preventDefault()
    if (editingRole) {
      updateRoleMutation.mutate(formData)
    } else {
      createRoleMutation.mutate(formData)
    }
  }

  const roles = rolesQuery.data ?? []
  const allPermissions = permissionsQuery.data ?? []

  if (!canManageRoles) {
    return (
      <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
        <PageTabs tabs={ACCESS_TABS} ariaLabel="Access sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Role management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not have permission to manage roles.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })} data-testid="roles-page">
      <PageTabs tabs={ACCESS_TABS} ariaLabel="Access sections" />
      <PageHeader
        title="Roles"
        subtitle="Define and manage roles and their associated permissions."
        primaryAction={
          <Button
            variant="contained"
            startIcon={<AddIcon />}
            disabled={!usersOn}
            title={usersOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={handleCreate}
            data-testid="create-role-button"
          >
            Create role
          </Button>
        }
      />
      {usersOn ? null : <CapabilitySwitchedOffNotice />}

      {rolesQuery.isError ? (
        <Alert severity="error" action={<RetryButton onRetry={rolesQuery.refetch} />}>{rolesQuery.error?.message}</Alert>
      ) : null}

      <TableContainer component={Card} elevation={1} sx={{ borderRadius: 2 }} data-testid="roles-table">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell sx={{ fontWeight: 600 }}>Name</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Description</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Permissions</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>System</TableCell>
              <TableCell align="right" sx={{ fontWeight: 600 }}>Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {rolesQuery.isLoading ? (
              <TableRow>
                <TableCell colSpan={5} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">Loading roles...</Typography>
                </TableCell>
              </TableRow>
            ) : roles.length === 0 ? (
              <TableRow>
                <TableCell colSpan={5} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">No roles found</Typography>
                </TableCell>
              </TableRow>
            ) : (
              roles.map((role) => (
                <TableRow key={role.id} hover data-testid="role-row">
                  <TableCell sx={{ fontWeight: 500 }}>{role.name}</TableCell>
                  <TableCell>{role.description}</TableCell>
                  <TableCell>
                    <Chip
                      label={pluralize(role.permissionCodes.length, 'permission')}
                      size="small"
                      variant="outlined"
                    />
                  </TableCell>
                  <TableCell>
                    {role.isSystem && (
                      <Chip label="System" color="info" size="small" sx={{ fontWeight: 500 }} />
                    )}
                  </TableCell>
                  <TableCell align="right">
                    <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}>
                      <Tooltip title={role.isSystem ? 'System roles cannot be edited' : 'Edit role'}>
                        <span>
                          <IconButton
                            size="small"
                            onClick={() => handleEdit(role)}
                            disabled={role.isSystem}
                            aria-label="Edit role"
                            data-testid="role-edit-button"
                          >
                            <EditIcon fontSize="small" />
                          </IconButton>
                        </span>
                      </Tooltip>
                      <Tooltip title={role.isSystem ? 'System roles cannot be deleted' : 'Delete role'}>
                        <span>
                          <IconButton
                            size="small"
                            color="error"
                            disabled={!usersOn || role.isSystem || deleteRoleMutation.isPending}
                            onClick={() => {
                              setRoleToDelete({ id: role.id, name: role.name })
                              setIsDeleteDialogOpen(true)
                            }}
                            aria-label="Delete role"
                            data-testid="role-delete-button"
                          >
                            <DeleteIcon fontSize="small" />
                          </IconButton>
                        </span>
                      </Tooltip>
                    </Stack>
                  </TableCell>
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
      </TableContainer>

      <Dialog open={isDialogOpen} onClose={() => setIsDialogOpen(false)} maxWidth="md" fullWidth>
        <DialogTitle>{editingRole ? 'Edit role' : 'Create new role'}</DialogTitle>
        <Box component="form" onSubmit={handleSubmit}>
          <DialogContent>
            <Stack spacing={2} sx={{ mt: 1 }}>
              <TextField
                label="Name"
                required
                fullWidth
                size="small"
                value={formData.name}
                onChange={(e) => setFormData({ ...formData, name: e.target.value })}
              />
              <TextField
                label="Description"
                required
                fullWidth
                size="small"
                multiline
                rows={2}
                value={formData.description}
                onChange={(e) => setFormData({ ...formData, description: e.target.value })}
              />

              {!editingRole && (
                <InfoCallout tone="warning">
                  <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                    Quick setup
                  </Typography>
                  <Typography variant="body2" sx={{ fontWeight: 600, mb: 2 }}>
                    Apply a preset role
                  </Typography>
                  <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ mb: 1 }}>
                    {rolePresets.map((preset) => (
                      <Card key={preset.id} sx={{ flex: 1, p: 1.5, display: 'flex', flexDirection: 'column' }}>
                        <Typography variant="subtitle2" sx={{ fontWeight: 600, mb: 0.5 }}>
                          {preset.name}
                        </Typography>
                        <Typography variant="caption" color="textSecondary" sx={{ mb: 1, flex: 1 }}>
                          {preset.description}
                        </Typography>
                        <Button
                          size="small"
                          variant="outlined"
                          disabled={!usersOn}
                          onClick={() => applyPreset(preset)}
                        >
                          Use this preset
                        </Button>
                      </Card>
                    ))}
                  </Stack>
                </InfoCallout>
              )}

              <FormControl component="fieldset" sx={{ mt: 2 }}>
                <FormLabel component="legend">
                  <Typography variant="subtitle2" sx={{ fontWeight: 600 }} color="textPrimary">
                    Permissions
                  </Typography>
                </FormLabel>
                <FormGroup sx={{ mt: 1, display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(250px, 1fr))' }}>
                  {allPermissions.map((permission) => (
                    <FormControlLabel
                      key={permission.code}
                      control={
                        <Checkbox
                          size="small"
                          checked={formData.permissionCodes.includes(permission.code)}
                          onChange={(e) => {
                            const codes = e.target.checked
                              ? [...formData.permissionCodes, permission.code]
                              : formData.permissionCodes.filter((c) => c !== permission.code)
                            setFormData({ ...formData, permissionCodes: codes })
                          }}
                        />
                      }
                      label={
                        <Box>
                          <Typography variant="body2">{permission.displayName}</Typography>
                          <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                            {permission.description}
                          </Typography>
                        </Box>
                      }
                    />
                  ))}
                </FormGroup>
              </FormControl>
            </Stack>
          </DialogContent>
          <DialogActions>
            <Button onClick={() => setIsDialogOpen(false)}>Cancel</Button>
            <Button
              type="submit"
              variant="contained"
              disabled={!usersOn || createRoleMutation.isPending || updateRoleMutation.isPending}
            >
              {editingRole ? 'Update role' : 'Create role'}
            </Button>
          </DialogActions>
        </Box>
      </Dialog>

      <Dialog open={isDeleteDialogOpen} onClose={() => { setIsDeleteDialogOpen(false); setDeleteRoleError(null) }}>
        <DialogTitle>Delete role</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Are you sure you want to delete role <strong>{roleToDelete?.name}</strong>? This action cannot be undone.
          </DialogContentText>
          {deleteRoleError ? (
            <Alert severity="error" sx={{ mt: 2 }}>{deleteRoleError}</Alert>
          ) : null}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setIsDeleteDialogOpen(false); setDeleteRoleError(null) }}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            onClick={() => roleToDelete && deleteRoleMutation.mutate(roleToDelete.id)}
            disabled={deleteRoleMutation.isPending}
          >
            {deleteRoleMutation.isPending ? 'Deleting...' : 'Delete'}
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
