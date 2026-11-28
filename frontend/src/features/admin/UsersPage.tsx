import { useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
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
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormLabel from '@mui/material/FormLabel'

import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { PageTabs } from '../layout/PageTabs'
import { ACCESS_TABS } from '../layout/pageTabsConfig'

function toneToChipColor(status: string): 'success' | 'warning' | 'error' | 'info' | 'default' {
  switch (status) {
    case 'Active': return 'success'
    case 'Pending': return 'warning'
    case 'Disabled': return 'error'
    default: return 'default'
  }
}

export function UsersPage() {
  const navigate = useNavigate()
  const permissions = usePermissions()
  const canManageUsers = permissions.includes('users.manage')
  const usersOn = useIsCapabilityOn('userManagement')

  const usersQuery = useQuery({ queryKey: queryKeys.users, queryFn: ({ signal }) => apiClient.admin.getUsers(signal) })
  const rolesQuery = useQuery({ queryKey: queryKeys.roles, queryFn: ({ signal }) => apiClient.admin.getRoles(signal) })

  const [isCreateDialogOpen, setIsCreateDialogOpen] = useState(false)
  const [isDeleteDialogOpen, setIsDeleteDialogOpen] = useState(false)
  const [userToDelete, setUserToDelete] = useState<{ id: string; displayName: string } | null>(null)

  const [newUser, setNewUser] = useState({
    userName: '',
    displayName: '',
    email: '',
    status: 'Active',
    password: '',
    roleIds: [] as string[],
  })

  const createUserMutation = useMutation({
    mutationFn: apiClient.admin.createUser,
    onSuccess: () => {
      setIsCreateDialogOpen(false)
      setNewUser({ userName: '', displayName: '', email: '', status: 'Active', password: '', roleIds: [] })
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
    },
  })

  const [deleteUserError, setDeleteUserError] = useState<string | null>(null)

  const deleteUserMutation = useMutation({
    mutationFn: apiClient.admin.deleteUser,
    onSuccess: () => {
      setIsDeleteDialogOpen(false)
      setUserToDelete(null)
      setDeleteUserError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
    },
    onError: (error: unknown) => {
      const detail = error instanceof ApiError ? error.message : 'Failed to delete user.'
      setDeleteUserError(detail)
    },
  })

  const users = usersQuery.data ?? []
  const roles = rolesQuery.data ?? []
  const adminUsers = users.filter((u) => u.roleNames.includes('Administrator'))

  if (!canManageUsers) {
    return (
      <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
        <PageTabs tabs={ACCESS_TABS} ariaLabel="Access sections" />
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>User management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not have permission to manage users.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })} data-testid="users-page">
      <PageTabs tabs={ACCESS_TABS} ariaLabel="Access sections" />
      <PageHeader
        title="Users"
        subtitle="Household members, their status and roles."
        primaryAction={
          <Button
            variant="contained"
            startIcon={<AddIcon />}
            disabled={!usersOn}
            title={usersOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
            onClick={() => setIsCreateDialogOpen(true)}
            data-testid="add-user-button"
          >
            Add user
          </Button>
        }
      />
      {usersOn ? null : <CapabilitySwitchedOffNotice />}

      <TableContainer component={Card} elevation={1} sx={{ borderRadius: 2 }} data-testid="users-table">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell sx={{ fontWeight: 600 }}>Display name</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Username</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Email</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Status</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Roles</TableCell>
              <TableCell sx={{ fontWeight: 600 }}>Linked identities</TableCell>
              <TableCell align="right" sx={{ fontWeight: 600 }}>Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {usersQuery.isLoading ? (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">Loading users...</Typography>
                </TableCell>
              </TableRow>
            ) : users.length === 0 ? (
              <TableRow>
                <TableCell colSpan={7} align="center" sx={{ py: 3 }}>
                  <Typography variant="body2" color="textSecondary">No users found</Typography>
                </TableCell>
              </TableRow>
            ) : (
              users.map((user) => {
                const isLastAdmin = user.roleNames.includes('Administrator') && adminUsers.length <= 1
                return (
                  <TableRow key={user.id} hover data-testid="user-row">
                    <TableCell sx={{ fontWeight: 500 }}>{user.displayName}</TableCell>
                    <TableCell>{user.userName}</TableCell>
                    <TableCell>{user.email || '—'}</TableCell>
                    <TableCell>
                      <Chip
                        label={user.status}
                        color={toneToChipColor(user.status)}
                        size="small"
                        sx={{ fontWeight: 500 }}
                      />
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }}>
                        {user.roleNames.map((role) => (
                          <Chip key={role} label={role} size="small" variant="outlined" />
                        ))}
                        {user.roleNames.length === 0 && (
                          <Typography variant="caption" color="textSecondary">No roles</Typography>
                        )}
                      </Stack>
                    </TableCell>
                    <TableCell>
                      <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'wrap' }}>
                        {user.externalIdentityLinks.map((identity) => (
                          <Tooltip key={identity.id} title={`Subject: ${identity.subject}`}>
                            <Chip
                              label={identity.providerName ?? identity.issuer}
                              size="small"
                              color="info"
                              variant="outlined"
                            />
                          </Tooltip>
                        ))}
                        {user.externalIdentityLinks.length === 0 && (
                          <Typography variant="caption" color="textSecondary">—</Typography>
                        )}
                      </Stack>
                    </TableCell>
                    <TableCell align="right">
                      <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}>
                        <Tooltip title="Edit user">
                          <IconButton
                            size="small"
                            onClick={() => navigate(`/app/admin/users/${user.id}`)}
                            aria-label="Edit user"
                            data-testid="user-edit-button"
                          >
                            <EditIcon fontSize="small" />
                          </IconButton>
                        </Tooltip>
                        <Tooltip title={isLastAdmin ? 'Cannot delete the last administrator' : 'Delete user'}>
                          <span>
                            <IconButton
                              size="small"
                              color="error"
                              disabled={!usersOn || isLastAdmin || deleteUserMutation.isPending}
                              onClick={() => {
                                setUserToDelete({ id: user.id, displayName: user.displayName })
                                setIsDeleteDialogOpen(true)
                              }}
                              aria-label={isLastAdmin ? 'Cannot delete the last administrator' : 'Delete user'}
                              data-testid="user-delete-button"
                            >
                              <DeleteIcon fontSize="small" />
                            </IconButton>
                          </span>
                        </Tooltip>
                      </Stack>
                    </TableCell>
                  </TableRow>
                )
              })
            )}
          </TableBody>
        </Table>
      </TableContainer>

      <Dialog open={isCreateDialogOpen} onClose={() => setIsCreateDialogOpen(false)} maxWidth="sm" fullWidth>
        <DialogTitle>Add new user</DialogTitle>
        <Box
          component="form"
          onSubmit={(e) => {
            e.preventDefault()
            createUserMutation.mutate(newUser)
          }}
        >
          <DialogContent>
            <Stack spacing={2} sx={{ mt: 1 }}>
              <TextField
                label="Username"
                required
                fullWidth
                size="small"
                value={newUser.userName}
                onChange={(e) => setNewUser({ ...newUser, userName: e.target.value })}
              />
              <TextField
                label="Display name"
                required
                fullWidth
                size="small"
                value={newUser.displayName}
                onChange={(e) => setNewUser({ ...newUser, displayName: e.target.value })}
              />
              <TextField
                label="Email"
                type="email"
                fullWidth
                size="small"
                value={newUser.email}
                onChange={(e) => setNewUser({ ...newUser, email: e.target.value })}
              />
              <FormControl fullWidth size="small">
                <InputLabel>Status</InputLabel>
                <Select
                  value={newUser.status}
                  label="Status"
                  onChange={(e) => setNewUser({ ...newUser, status: e.target.value })}
                >
                  <MenuItem value="Active">Active</MenuItem>
                  <MenuItem value="Pending">Pending</MenuItem>
                  <MenuItem value="Disabled">Disabled</MenuItem>
                </Select>
              </FormControl>
              <TextField
                label="Password"
                type="password"
                fullWidth
                size="small"
                value={newUser.password}
                onChange={(e) => setNewUser({ ...newUser, password: e.target.value })}
              />
              {roles.length > 0 && (
                <FormControl component="fieldset">
                  <FormLabel component="legend">
                    <Typography variant="caption" color="textSecondary">Initial roles</Typography>
                  </FormLabel>
                  <FormGroup row>
                    {roles.map((role) => (
                      <FormControlLabel
                        key={role.id}
                        control={
                          <Checkbox
                            size="small"
                            checked={newUser.roleIds.includes(role.id)}
                            onChange={(event) =>
                              setNewUser((current) => ({
                                ...current,
                                roleIds: event.target.checked
                                  ? [...current.roleIds, role.id]
                                  : current.roleIds.filter((roleId) => roleId !== role.id),
                              }))
                            }
                          />
                        }
                        label={<Typography variant="body2">{role.name}</Typography>}
                      />
                    ))}
                  </FormGroup>
                </FormControl>
              )}
            </Stack>
          </DialogContent>
          <DialogActions>
            <Button onClick={() => setIsCreateDialogOpen(false)}>Cancel</Button>
            <Button
              type="submit"
              variant="contained"
              disabled={createUserMutation.isPending}
            >
              {createUserMutation.isPending ? 'Creating...' : 'Create user'}
            </Button>
          </DialogActions>
        </Box>
      </Dialog>

      <Dialog open={isDeleteDialogOpen} onClose={() => { setIsDeleteDialogOpen(false); setDeleteUserError(null) }}>
        <DialogTitle>Delete user</DialogTitle>
        <DialogContent>
          <DialogContentText>
            Are you sure you want to delete user <strong>{userToDelete?.displayName}</strong>? This action cannot be undone.
          </DialogContentText>
          {deleteUserError ? (
            <Alert severity="error" sx={{ mt: 2 }}>{deleteUserError}</Alert>
          ) : null}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setIsDeleteDialogOpen(false); setDeleteUserError(null) }}>Cancel</Button>
          <Button
            color="error"
            variant="contained"
            onClick={() => userToDelete && deleteUserMutation.mutate(userToDelete.id)}
            disabled={deleteUserMutation.isPending}
          >
            {deleteUserMutation.isPending ? 'Deleting...' : 'Delete'}
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
