import { useMemo, useState } from 'react'
import { Link as RouterLink, useParams } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
import type { PersonalAccessToken, AdminUser } from '../../contracts/generated/identity'
import { PageHeader } from '../../components/PageHeader'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Checkbox from '@mui/material/Checkbox'
import CircularProgress from '@mui/material/CircularProgress'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormGroup from '@mui/material/FormGroup'
import Grid from '@mui/material/Grid'
import IconButton from '@mui/material/IconButton'
import InputLabel from '@mui/material/InputLabel'
import Link from '@mui/material/Link'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import Chip from '@mui/material/Chip'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import ArrowBackIcon from '@mui/icons-material/ArrowBack'
import DeleteIcon from '@mui/icons-material/Delete'
import ScheduleIcon from '@mui/icons-material/Schedule'

import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore, useIsCapabilityOn, usePermissions } from '../auth/authStore'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { Timestamp } from '../../lib/Timestamp'

const DAYS_OF_WEEK = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'] as const

const SET_A_PASSWORD_FIRST = 'Set a password on this account first, then unlink.'
const OWN_SECURITY_SETTINGS_PATH = '/app/settings/security'
const OWN_ACCOUNT_NOTICE = 'This is your own account. Your access and second factors cannot be changed here: only the built-in administrator changes another administrator\'s access, and nobody changes the built-in administrator\'s. Your own sign-in methods change from your security settings.'

interface TimeWindowsDialogProps {
  open: boolean
  onClose: () => void
  userId: string
  deviceId: string
  deviceName: string
}

interface LocalTimeWindow {
  id: string
  dayOfWeek: string
  startTime: string
  endTime: string
}

function TimeWindowsDialog({ open, onClose, userId, deviceId, deviceName }: TimeWindowsDialogProps) {
  const [deletedIds, setDeletedIds] = useState(() => new Set<string>())
  const [addedWindows, setAddedWindows] = useState<LocalTimeWindow[]>([])
  const [newWindow, setNewWindow] = useState({ dayOfWeek: 'Monday', startTime: '08:00', endTime: '18:00' })
  const [addError, setAddError] = useState<string | null>(null)

  const timeWindowsQuery = useQuery({
    queryKey: queryKeys.userDeviceTimeWindows(userId, deviceId),
    queryFn: () => apiClient.admin.getUserDeviceTimeWindows(userId, deviceId),
    enabled: open,
  })

  const localWindows = useMemo(() => {
    const serverWindows = (timeWindowsQuery.data ?? []).filter((w) => !deletedIds.has(w.id))
    return [...serverWindows, ...addedWindows]
  }, [timeWindowsQuery.data, deletedIds, addedWindows])

  const saveMutation = useMutation({
    mutationFn: () =>
      apiClient.admin.setUserDeviceTimeWindows(
        userId,
        deviceId,
        localWindows.map((w) => ({ dayOfWeek: w.dayOfWeek, startTime: w.startTime, endTime: w.endTime })),
      ),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userDeviceTimeWindows(userId, deviceId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.userDeviceAccess(userId) })
      onClose()
    },
  })

  const handleAdd = () => {
    if (newWindow.startTime === newWindow.endTime) {
      setAddError('Start and end time must differ.')
      return
    }
    setAddError(null)
    setAddedWindows((prev) => [...prev, { id: crypto.randomUUID(), ...newWindow }])
    setNewWindow({ dayOfWeek: 'Monday', startTime: '08:00', endTime: '18:00' })
  }

  const handleDelete = (id: string) => {
    if (addedWindows.some((w) => w.id === id)) {
      setAddedWindows((prev) => prev.filter((w) => w.id !== id))
    } else {
      setDeletedIds((prev) => new Set([...prev, id]))
    }
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <ScheduleIcon color="primary" fontSize="small" />
          <span>Access time windows</span>
        </Box>
        <Typography variant="body2" color="textSecondary">{deviceName}</Typography>
      </DialogTitle>
      <DialogContent dividers>
        {timeWindowsQuery.isLoading ? (
          <Box sx={{ display: 'flex', justifyContent: 'center', py: 2 }}>
            <CircularProgress size={24} />
          </Box>
        ) : (
          <Stack spacing={2}>
            <Typography variant="caption" color="textSecondary">
              If time windows are configured, the user can only access this device during the specified intervals
              (home local time). Outside these windows the device is hidden from them whatever their role or override
              mode. The windows do not limit its analytics and utility data. A window whose end is before its start
              runs past midnight into the next day.
            </Typography>
            {localWindows.length === 0 ? (
              <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic' }}>
                No time windows — access follows role and override mode at all times.
              </Typography>
            ) : (
              <Table size="small">
                <TableHead>
                  <TableRow>
                    <TableCell sx={{ fontWeight: 600 }}>Day</TableCell>
                    <TableCell sx={{ fontWeight: 600 }}>Start</TableCell>
                    <TableCell sx={{ fontWeight: 600 }}>End</TableCell>
                    <TableCell />
                  </TableRow>
                </TableHead>
                <TableBody>
                  {localWindows.map((w) => (
                    <TableRow key={w.id}>
                      <TableCell>{w.dayOfWeek}</TableCell>
                      <TableCell>{w.startTime}</TableCell>
                      <TableCell>{w.endTime}{w.endTime < w.startTime ? ' (next day)' : ''}</TableCell>
                      <TableCell sx={{ pr: 0, textAlign: 'right' }}>
                        <IconButton size="small" aria-label="Remove time window" onClick={() => handleDelete(w.id)}>
                          <DeleteIcon fontSize="small" />
                        </IconButton>
                      </TableCell>
                    </TableRow>
                  ))}
                </TableBody>
              </Table>
            )}

            <Divider />

            <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>Add window</Typography>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start', flexWrap: 'wrap' }}>
              <FormControl size="small" sx={{ minWidth: 130 }}>
                <InputLabel>Day</InputLabel>
                <Select
                  label="Day"
                  value={newWindow.dayOfWeek}
                  onChange={(e) => setNewWindow((prev) => ({ ...prev, dayOfWeek: e.target.value }))}
                >
                  {DAYS_OF_WEEK.map((d) => (
                    <MenuItem key={d} value={d}>{d}</MenuItem>
                  ))}
                </Select>
              </FormControl>
              <TextField
                size="small"
                label="Start"
                type="time"
                value={newWindow.startTime}
                onChange={(e) => setNewWindow((prev) => ({ ...prev, startTime: e.target.value }))}
                slotProps={{ inputLabel: { shrink: true } }}
                sx={{ width: 150 }}
              />
              <TextField
                size="small"
                label="End"
                type="time"
                value={newWindow.endTime}
                onChange={(e) => setNewWindow((prev) => ({ ...prev, endTime: e.target.value }))}
                slotProps={{ inputLabel: { shrink: true } }}
                sx={{ width: 150 }}
              />
              <Button variant="outlined" size="small" startIcon={<AddIcon />} onClick={handleAdd} sx={{ mt: 0.5 }}>
                Add
              </Button>
            </Stack>
            {addError !== null && <Alert severity="error">{addError}</Alert>}
          </Stack>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={saveMutation.isPending}>Cancel</Button>
        <Button
          variant="contained"
          onClick={() => saveMutation.mutate()}
          disabled={saveMutation.isPending || timeWindowsQuery.isLoading}
        >
          {saveMutation.isPending ? 'Saving...' : 'Save'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

interface UserProfileFormProps {
  user: AdminUser
  onSave: (data: { displayName: string; email: string; status: string; password?: string }) => void
  isPending: boolean
  writable: boolean
  isSelf: boolean
}

function UserProfileForm({ user, onSave, isPending, writable, isSelf }: UserProfileFormProps) {
  const [formData, setFormData] = useState({
    displayName: user.displayName,
    email: user.email ?? '',
    status: user.status,
    password: '',
  })

  return (
    <Box
      component="form"
      onSubmit={(e) => {
        e.preventDefault()
        onSave(formData)
      }}
    >
      <Stack spacing={2}>
        <TextField
          label="Display name"
          fullWidth
          size="small"
          value={formData.displayName}
          onChange={(e) => setFormData({ ...formData, displayName: e.target.value })}
        />
        <TextField
          label="Email"
          type="email"
          fullWidth
          size="small"
          value={formData.email}
          onChange={(e) => setFormData({ ...formData, email: e.target.value })}
        />
        <FormControl fullWidth size="small">
          <InputLabel id="user-status-label">Status</InputLabel>
          <Select
            labelId="user-status-label"
            id="user-status-select"
            value={formData.status}
            label="Status"
            onChange={(e) => setFormData({ ...formData, status: e.target.value })}
          >
            <MenuItem value="Active">Active</MenuItem>
            <MenuItem value="Pending">Pending</MenuItem>
            <MenuItem value="Disabled">Disabled</MenuItem>
          </Select>
        </FormControl>
        {isSelf ? (
          <Typography variant="body2" color="textSecondary">
            Change your own password from <Link component={RouterLink} to={OWN_SECURITY_SETTINGS_PATH}>your security settings</Link>.
          </Typography>
        ) : (
          <TextField
            label="Password"
            type="password"
            fullWidth
            size="small"
            value={formData.password}
            onChange={(e) => setFormData({ ...formData, password: e.target.value })}
            placeholder="Leave blank to keep current password"
          />
        )}
        <Button
          type="submit"
          variant="contained"
          disabled={isPending || !writable}
          title={writable ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
          sx={{ alignSelf: 'flex-start' }}
        >
          {isPending ? 'Saving...' : 'Save profile'}
        </Button>
      </Stack>
    </Box>
  )
}

interface SceneTimeWindowsDialogProps {
  open: boolean
  onClose: () => void
  userId: string
  sceneId: string
  sceneName: string
}

function SceneTimeWindowsDialog({ open, onClose, userId, sceneId, sceneName }: SceneTimeWindowsDialogProps) {
  const [deletedIds, setDeletedIds] = useState(() => new Set<string>())
  const [addedWindows, setAddedWindows] = useState<LocalTimeWindow[]>([])
  const [newWindow, setNewWindow] = useState({ dayOfWeek: 'Saturday', startTime: '18:00', endTime: '22:00' })
  const [addError, setAddError] = useState<string | null>(null)

  const timeWindowsQuery = useQuery({
    queryKey: queryKeys.userSceneTimeWindows(userId, sceneId),
    queryFn: () => apiClient.admin.getUserSceneTimeWindows(userId, sceneId),
    enabled: open,
  })

  const localWindows = useMemo(() => {
    const serverWindows = (timeWindowsQuery.data ?? []).filter((w) => !deletedIds.has(w.id))
    return [...serverWindows, ...addedWindows]
  }, [timeWindowsQuery.data, deletedIds, addedWindows])

  const saveMutation = useMutation({
    mutationFn: () =>
      apiClient.admin.setUserSceneTimeWindows(
        userId,
        sceneId,
        localWindows.map((w) => ({ dayOfWeek: w.dayOfWeek, startTime: w.startTime, endTime: w.endTime })),
      ),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userSceneTimeWindows(userId, sceneId) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.userSceneAccess(userId) })
      onClose()
    },
  })

  const handleAdd = () => {
    if (newWindow.startTime === newWindow.endTime) {
      setAddError('Start and end time must differ.')
      return
    }
    setAddError(null)
    setAddedWindows((prev) => [...prev, { id: crypto.randomUUID(), ...newWindow }])
    setNewWindow({ dayOfWeek: 'Saturday', startTime: '18:00', endTime: '22:00' })
  }

  const handleDelete = (id: string) => {
    if (addedWindows.some((w) => w.id === id)) {
      setAddedWindows((prev) => prev.filter((w) => w.id !== id))
    } else {
      setDeletedIds((prev) => new Set([...prev, id]))
    }
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <ScheduleIcon color="primary" fontSize="small" />
          <span>Scene access time windows</span>
        </Box>
        <Typography variant="body2" color="textSecondary">{sceneName}</Typography>
      </DialogTitle>
      <DialogContent dividers>
        {timeWindowsQuery.isLoading ? (
          <Box sx={{ display: 'flex', justifyContent: 'center', py: 2 }}>
            <CircularProgress size={24} />
          </Box>
        ) : (
          <Stack spacing={2}>
            <Typography variant="caption" color="textSecondary">
              If time windows are configured, the user can only see and activate this scene during the specified
              intervals (home local time). Outside these windows the scene is hidden from them. A window whose end is
              before its start runs past midnight into the next day.
            </Typography>
            {localWindows.length === 0 ? (
              <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic' }}>
                No time windows — access follows the override mode at all times.
              </Typography>
            ) : (
              <Table size="small">
                <TableHead>
                  <TableRow>
                    <TableCell sx={{ fontWeight: 600 }}>Day</TableCell>
                    <TableCell sx={{ fontWeight: 600 }}>Start</TableCell>
                    <TableCell sx={{ fontWeight: 600 }}>End</TableCell>
                    <TableCell />
                  </TableRow>
                </TableHead>
                <TableBody>
                  {localWindows.map((w) => (
                    <TableRow key={w.id}>
                      <TableCell>{w.dayOfWeek}</TableCell>
                      <TableCell>{w.startTime}</TableCell>
                      <TableCell>{w.endTime}{w.endTime < w.startTime ? ' (next day)' : ''}</TableCell>
                      <TableCell sx={{ pr: 0, textAlign: 'right' }}>
                        <IconButton size="small" aria-label="Remove time window" onClick={() => handleDelete(w.id)}>
                          <DeleteIcon fontSize="small" />
                        </IconButton>
                      </TableCell>
                    </TableRow>
                  ))}
                </TableBody>
              </Table>
            )}

            <Divider />

            <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>Add window</Typography>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start', flexWrap: 'wrap' }}>
              <FormControl size="small" sx={{ minWidth: 130 }}>
                <InputLabel>Day</InputLabel>
                <Select
                  label="Day"
                  value={newWindow.dayOfWeek}
                  onChange={(e) => setNewWindow((prev) => ({ ...prev, dayOfWeek: e.target.value }))}
                >
                  {DAYS_OF_WEEK.map((d) => (
                    <MenuItem key={d} value={d}>{d}</MenuItem>
                  ))}
                </Select>
              </FormControl>
              <TextField
                size="small"
                label="Start"
                type="time"
                value={newWindow.startTime}
                onChange={(e) => setNewWindow((prev) => ({ ...prev, startTime: e.target.value }))}
                slotProps={{ inputLabel: { shrink: true } }}
                sx={{ width: 150 }}
              />
              <TextField
                size="small"
                label="End"
                type="time"
                value={newWindow.endTime}
                onChange={(e) => setNewWindow((prev) => ({ ...prev, endTime: e.target.value }))}
                slotProps={{ inputLabel: { shrink: true } }}
                sx={{ width: 150 }}
              />
              <Button variant="outlined" size="small" startIcon={<AddIcon />} onClick={handleAdd} sx={{ mt: 0.5 }}>
                Add
              </Button>
            </Stack>
            {addError !== null && <Alert severity="error">{addError}</Alert>}
          </Stack>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={saveMutation.isPending}>Cancel</Button>
        <Button
          variant="contained"
          onClick={() => saveMutation.mutate()}
          disabled={saveMutation.isPending || timeWindowsQuery.isLoading}
        >
          {saveMutation.isPending ? 'Saving...' : 'Save'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

export function UserEditPage() {
  const { userId } = useParams<{ userId: string }>()
  const permissions = usePermissions()
  const canManageUsers = permissions.includes('users.manage')
  const usersOn = useIsCapabilityOn('userManagement')
  const currentUserId = useAuthStore((state) => state.user?.id)

  const usersQuery = useQuery({ queryKey: queryKeys.users, queryFn: ({ signal }) => apiClient.admin.getUsers(signal) })
  const rolesQuery = useQuery({ queryKey: queryKeys.roles, queryFn: ({ signal }) => apiClient.admin.getRoles(signal) })
  const userDeviceAccessQuery = useQuery({
    queryKey: queryKeys.userDeviceAccess(userId ?? 'missing'),
    queryFn: () => apiClient.admin.getUserDeviceAccess(userId ?? ''),
    enabled: Boolean(userId && canManageUsers),
  })
  const userSceneAccessQuery = useQuery({
    queryKey: queryKeys.userSceneAccess(userId ?? 'missing'),
    queryFn: () => apiClient.admin.getUserSceneAccess(userId ?? ''),
    enabled: Boolean(userId && canManageUsers),
  })

  const user = usersQuery.data?.find((u) => u.id === userId)
  const roles = rolesQuery.data ?? []

  const updateUserMutation = useMutation({
    mutationFn: (payload: { displayName: string; email: string; status: string; password?: string }) =>
      apiClient.admin.updateUser(userId!, {
        ...payload,
        email: payload.email || null,
        password: payload.password || null,
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
    },
  })

  const updateUserRolesMutation = useMutation({
    mutationFn: (roleIds: string[]) => apiClient.admin.updateUserRoles(userId!, roleIds),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
    },
  })

  const [timeWindowDialog, setTimeWindowDialog] = useState<{ deviceId: string; deviceName: string } | null>(null)

  const updateDeviceAccessMutation = useMutation({
    mutationFn: ({ deviceId, mode }: { deviceId: string; mode: string | null }) =>
      apiClient.admin.updateUserDeviceAccess(userId!, deviceId, mode),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userDeviceAccess(userId!) })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true })
    },
  })

  const [sceneTimeWindowDialog, setSceneTimeWindowDialog] = useState<{ sceneId: string; sceneName: string } | null>(null)

  const updateSceneAccessMutation = useMutation({
    mutationFn: ({ sceneId, mode }: { sceneId: string; mode: string | null }) =>
      apiClient.admin.updateUserSceneAccess(userId!, sceneId, mode),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.userSceneAccess(userId!) })
    },
  })

  const tokensQuery = useQuery({
    queryKey: queryKeys.adminUserTokens(userId ?? 'missing'),
    queryFn: ({ signal }) => apiClient.admin.getUserTokens(userId ?? '', signal),
    enabled: Boolean(userId && canManageUsers),
  })

  const [revokeTokenDialog, setRevokeTokenDialog] = useState<{ token: PersonalAccessToken | null; all: boolean }>(
    { token: null, all: false },
  )
  const [tokenActionError, setTokenActionError] = useState<string | null>(null)
  const [clear2faDialogOpen, setClear2faDialogOpen] = useState(false)
  const [clear2faError, setClear2faError] = useState<string | null>(null)
  const [clear2faSuccess, setClear2faSuccess] = useState(false)
  const [clearWebAuthnDialogOpen, setClearWebAuthnDialogOpen] = useState(false)
  const [clearWebAuthnError, setClearWebAuthnError] = useState<string | null>(null)
  const [clearWebAuthnResult, setClearWebAuthnResult] = useState<number | null>(null)

  const clear2faMutation = useMutation({
    mutationFn: () => apiClient.admin.clearUser2fa(userId!),
    onSuccess: () => {
      setClear2faError(null)
      setClear2faSuccess(true)
      setClear2faDialogOpen(false)
    },
    onError: (error: Error) => {
      setClear2faError(error.message)
    },
  })

  const clearWebAuthnMutation = useMutation({
    mutationFn: () => apiClient.admin.clearUserWebAuthn(userId!),
    onSuccess: (data) => {
      setClearWebAuthnError(null)
      setClearWebAuthnResult(data.revokedCount)
      setClearWebAuthnDialogOpen(false)
    },
    onError: (error: Error) => {
      setClearWebAuthnError(error.message)
    },
  })

  const revokeTokenMutation = useMutation({
    mutationFn: (tokenId: string) => apiClient.admin.revokeUserToken(userId!, tokenId),
    onSuccess: () => {
      setRevokeTokenDialog({ token: null, all: false })
      setTokenActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.adminUserTokens(userId!) })
    },
    onError: (error: Error) => {
      setTokenActionError(error.message)
    },
  })

  const revokeAllTokensMutation = useMutation({
    mutationFn: () => apiClient.admin.revokeAllUserTokens(userId!),
    onSuccess: () => {
      setRevokeTokenDialog({ token: null, all: false })
      setTokenActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.adminUserTokens(userId!) })
    },
    onError: (error: Error) => {
      setTokenActionError(error.message)
    },
  })

  const oidcProvidersQuery = useQuery({
    queryKey: queryKeys.auth.oidcProviders,
    queryFn: ({ signal }) => apiClient.auth.getOidcProviders(signal),
    enabled: canManageUsers,
  })

  const signInMethodsQuery = useQuery({
    queryKey: queryKeys.adminUserSignInMethods(userId ?? 'missing'),
    queryFn: ({ signal }) => apiClient.admin.getSignInMethods(userId ?? '', signal),
    enabled: Boolean(userId && canManageUsers),
  })

  const signInMethods = signInMethodsQuery.data

  const lastWayInLink =
    signInMethods && !signInMethods.hasPassword && signInMethods.usableLinks.length === 1
      ? signInMethods.usableLinks[0]
      : null

  const [unlinkIdentityDialog, setUnlinkIdentityDialog] = useState<AdminUser['externalIdentityLinks'][number] | null>(null)
  const [identityError, setIdentityError] = useState<string | null>(null)
  const [linkProviderId, setLinkProviderId] = useState('')
  const [linkSubject, setLinkSubject] = useState('')

  const unlinkIdentityMutation = useMutation({
    mutationFn: (linkId: string) => apiClient.admin.unlinkExternalIdentity(userId!, linkId),
    onSuccess: () => {
      setIdentityError(null)
      setUnlinkIdentityDialog(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
      void queryClient.invalidateQueries({ queryKey: queryKeys.adminUserSignInMethods(userId!) })
    },
    onError: (error: Error) => {
      setIdentityError(error.message)
    },
  })

  const linkIdentityMutation = useMutation({
    mutationFn: () => apiClient.admin.linkExternalIdentity(userId!, { providerId: linkProviderId, subject: linkSubject.trim() }),
    onSuccess: () => {
      setIdentityError(null)
      setLinkSubject('')
      void queryClient.invalidateQueries({ queryKey: queryKeys.users })
      void queryClient.invalidateQueries({ queryKey: queryKeys.adminUserSignInMethods(userId!) })
    },
    onError: (error: Error) => {
      setIdentityError(error.message)
    },
  })

  if (!canManageUsers) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>User management is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not have permission to manage users.
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (usersQuery.isLoading || rolesQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', py: 8 }}>
        <CircularProgress />
      </Box>
    )
  }

  if (!user) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error">User not found</Alert>
        <Button
          component={RouterLink}
          to="/app/admin/users"
          startIcon={<ArrowBackIcon />}
          sx={{ mt: 2 }}
        >
          Back to users
        </Button>
      </Box>
    )
  }

  const isSelf = user.id === currentUserId

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <Box sx={{ mb: 1 }}>
        <Link
          component={RouterLink}
          to="/app/admin/users"
          sx={{ display: 'inline-flex', alignItems: 'center', gap: 0.5, textDecoration: 'none', color: 'text.secondary', '&:hover': { color: 'primary.main' } }}
        >
          <ArrowBackIcon sx={{ fontSize: 18 }} />
          <Typography variant="body2" sx={{ fontWeight: 500 }}>Back to users</Typography>
        </Link>
      </Box>

      <PageHeader
        title={`Edit user: ${user.displayName}`}
        subtitle="Profile, roles and device access overrides."
      />
      {usersOn ? null : <CapabilitySwitchedOffNotice />}
      {isSelf && <Alert severity="info">{OWN_ACCOUNT_NOTICE}</Alert>}

      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 6 }}>
          <Stack spacing={3}>
            <Card elevation={1} sx={{ borderRadius: 2 }}>
              <CardContent sx={{ p: 3 }}>
                <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }} gutterBottom>
                  Profile details
                </Typography>
                <UserProfileForm
                  key={user.id}
                  user={user}
                  onSave={(data) => updateUserMutation.mutate(data)}
                  isPending={updateUserMutation.isPending}
                  writable={usersOn}
                  isSelf={isSelf}
                />
              </CardContent>
            </Card>

            <Card elevation={1} sx={{ borderRadius: 2 }}>
              <CardContent sx={{ p: 3 }}>
                <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }} gutterBottom>
                  Role assignments
                </Typography>
                <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                  Roles aggregate permissions that define what this user can do.
                </Typography>
                <FormGroup>
                  {roles.map((role) => (
                    <FormControlLabel
                      key={role.id}
                      control={
                        <Checkbox
                          size="small"
                          checked={user.roleIds.includes(role.id)}
                          disabled={updateUserRolesMutation.isPending || !usersOn}
                          onChange={(e) => {
                            const nextRoleIds = e.target.checked
                              ? [...user.roleIds, role.id]
                              : user.roleIds.filter((id) => id !== role.id)
                            updateUserRolesMutation.mutate(nextRoleIds)
                          }}
                        />
                      }
                      label={
                        <Box>
                          <Typography variant="body2" sx={{ fontWeight: 500 }}>{role.name}</Typography>
                          <Typography variant="caption" color="textSecondary">{role.description}</Typography>
                        </Box>
                      }
                    />
                  ))}
                </FormGroup>
              </CardContent>
            </Card>

            <Card elevation={1} sx={{ borderRadius: 2 }}>
              <CardContent sx={{ p: 3 }}>
                <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }} gutterBottom>
                  External identities
                </Typography>
                <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                  IdP identities linked to this account.
                </Typography>
                {identityError && unlinkIdentityDialog === null && (
                  <Alert severity="error" role="alert" sx={{ mb: 2 }} onClose={() => setIdentityError(null)}>
                    {identityError}
                  </Alert>
                )}
                {lastWayInLink && (
                  <Alert severity="info" sx={{ mb: 2 }}>
                    {lastWayInLink.providerName} is this account&apos;s only way to sign in: there is no
                    password, and no other linked identity resolves to a configured provider.{' '}
                    {SET_A_PASSWORD_FIRST}
                  </Alert>
                )}
                {user.externalIdentityLinks.length === 0 ? (
                  <Typography variant="body2" color="textSecondary">No external identities linked.</Typography>
                ) : (
                  <Table size="small">
                    <TableHead>
                      <TableRow>
                        <TableCell sx={{ fontWeight: 600 }}>Provider</TableCell>
                        <TableCell sx={{ fontWeight: 600 }}>Issuer</TableCell>
                        <TableCell sx={{ fontWeight: 600 }}>Subject</TableCell>
                        <TableCell sx={{ fontWeight: 600 }}>Linked at</TableCell>
                        <TableCell sx={{ fontWeight: 600 }} align="right">Actions</TableCell>
                      </TableRow>
                    </TableHead>
                    <TableBody>
                      {user.externalIdentityLinks.map((identity) => (
                        <TableRow key={identity.id}>
                          <TableCell>
                            {identity.providerName ? (
                              <Chip label={identity.providerName} size="small" color="info" variant="outlined" />
                            ) : (
                              <Typography variant="caption" color="textSecondary">—</Typography>
                            )}
                          </TableCell>
                          <TableCell>
                            <Tooltip title={identity.issuer}>
                              <Typography variant="caption" sx={{ maxWidth: 160, display: 'block', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                                {identity.issuer}
                              </Typography>
                            </Tooltip>
                          </TableCell>
                          <TableCell>
                            <Tooltip title={identity.subject}>
                              <Typography variant="caption" sx={{ maxWidth: 160, display: 'block', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                                {identity.subject}
                              </Typography>
                            </Tooltip>
                          </TableCell>
                          <TableCell>
                            <Typography variant="caption" color="textSecondary">
                              <Timestamp value={identity.linkedAtUtc} fallback="—" />
                            </Typography>
                          </TableCell>
                          <TableCell align="right">
                            <Tooltip
                              title={lastWayInLink?.linkId === identity.id ? SET_A_PASSWORD_FIRST : 'Unlink this identity'}
                            >
                              <span>
                                <IconButton
                                  size="small"
                                  aria-label={`Unlink ${identity.providerName ?? 'external'} identity`}
                                  onClick={() => setUnlinkIdentityDialog(identity)}
                                  disabled={!usersOn || unlinkIdentityMutation.isPending || lastWayInLink?.linkId === identity.id}
                                >
                                  <DeleteIcon fontSize="small" />
                                </IconButton>
                              </span>
                            </Tooltip>
                          </TableCell>
                        </TableRow>
                      ))}
                    </TableBody>
                  </Table>
                )}

                {!isSelf && (
                  <>
                    <Divider sx={{ my: 2 }} />
                    <Typography variant="body2" sx={{ fontWeight: 600, mb: 1 }}>Link an identity</Typography>
                    <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1.5 }}>
                      Paste the provider&apos;s subject (the <code>sub</code> claim) shown on the account that
                      currently owns it. Use this to move a sign-in that attached itself to the wrong account.
                    </Typography>
                    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: 'flex-start' }}>
                      <FormControl size="small" sx={{ minWidth: 160 }}>
                        <InputLabel id={`link-provider-label-${user.id}`}>Provider</InputLabel>
                        <Select
                          labelId={`link-provider-label-${user.id}`}
                          label="Provider"
                          value={linkProviderId}
                          onChange={(event) => setLinkProviderId(event.target.value)}
                        >
                          {(oidcProvidersQuery.data ?? []).map((provider) => (
                            <MenuItem key={provider.id} value={provider.id}>{provider.name}</MenuItem>
                          ))}
                        </Select>
                      </FormControl>
                      <TextField
                        label="Subject"
                        size="small"
                        value={linkSubject}
                        onChange={(event) => setLinkSubject(event.target.value)}
                        sx={{ flex: 1, minWidth: 200 }}
                      />
                      <Button
                        variant="outlined"
                        startIcon={<AddIcon />}
                        disabled={!usersOn || !linkProviderId || linkSubject.trim().length === 0 || linkIdentityMutation.isPending}
                        title={usersOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE}
                        onClick={() => linkIdentityMutation.mutate()}
                      >
                        Link
                      </Button>
                    </Stack>
                  </>
                )}
                {(oidcProvidersQuery.data ?? []).length === 0 && (
                  <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
                    No identity providers are available. Configure one — or re-enable OIDC — under
                    System → Integrations → OIDC. Unlinking works either way.
                  </Typography>
                )}
              </CardContent>
            </Card>

            <Dialog open={unlinkIdentityDialog !== null} onClose={() => setUnlinkIdentityDialog(null)} maxWidth="xs" fullWidth>
              <DialogTitle>Unlink external identity?</DialogTitle>
              <DialogContent>
                <Typography variant="body2">
                  {user.displayName} will no longer be able to sign in through{' '}
                  {unlinkIdentityDialog?.providerName ?? 'this provider'} with that identity.
                </Typography>
                {identityError && (
                  <Alert severity="error" role="alert" sx={{ mt: 2 }}>
                    {identityError}
                  </Alert>
                )}
                {isSelf && (
                  <Alert severity="info" sx={{ mt: 2 }}>
                    This is your own account — unlinking signs you out of every active session, including
                    this one.
                  </Alert>
                )}
              </DialogContent>
              <DialogActions>
                <Button onClick={() => setUnlinkIdentityDialog(null)}>Cancel</Button>
                <Button
                  color="error"
                  variant="contained"
                  disabled={unlinkIdentityMutation.isPending}
                  onClick={() => unlinkIdentityDialog && unlinkIdentityMutation.mutate(unlinkIdentityDialog.id)}
                >
                  {unlinkIdentityMutation.isPending ? 'Unlinking…' : 'Unlink'}
                </Button>
              </DialogActions>
            </Dialog>
          </Stack>
        </Grid>

        <Grid size={{ xs: 12, lg: 6 }}>
          <Stack spacing={3}>
          <Card elevation={1} sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 3 }}>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Device access overrides
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
                Explicit overrides
              </Typography>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                Hide devices or restrict them to view-only mode for this specific user.
              </Typography>

              {userDeviceAccessQuery.isLoading ? (
                <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
                  <CircularProgress size={24} />
                </Box>
              ) : (
                <Table size="small">
                  <TableBody>
                    {(userDeviceAccessQuery.data ?? []).map((deviceAccess) => (
                      <TableRow key={deviceAccess.deviceId}>
                        <TableCell sx={{ pl: 0 }}>
                          <Typography variant="body2" sx={{ fontWeight: 600 }}>{deviceAccess.deviceName}</Typography>
                          <Typography variant="caption" color="textSecondary">
                            {deviceAccess.roomName ?? 'Unassigned room'}
                          </Typography>
                          {(deviceAccess.timeWindows?.length ?? 0) > 0 && (
                            <Box sx={{ mt: 0.5 }}>
                              <Chip
                                icon={<ScheduleIcon />}
                                label={`${deviceAccess.timeWindows!.length} time window${deviceAccess.timeWindows!.length > 1 ? 's' : ''}`}
                                size="small"
                                color="warning"
                                variant="outlined"
                              />
                            </Box>
                          )}
                        </TableCell>
                        <TableCell>
                          <FormControl size="small" fullWidth>
                            <Select
                              native
                              slotProps={{ input: { 'aria-label': `Access override for ${deviceAccess.deviceName}` } }}
                              value={deviceAccess.overrideMode ?? 'none'}
                              disabled={updateDeviceAccessMutation.isPending || !usersOn || isSelf}
                              onChange={(event) =>
                                updateDeviceAccessMutation.mutate({
                                  deviceId: deviceAccess.deviceId,
                                  mode: event.target.value === 'none' ? null : event.target.value,
                                })
                              }
                            >
                              <option value="none">Role default</option>
                              <option value="Hidden">Hidden</option>
                              <option value="ViewOnly">View only</option>
                            </Select>
                          </FormControl>
                        </TableCell>
                        <TableCell sx={{ pr: 0 }}>
                          <Stack spacing={0.5} sx={{ alignItems: 'flex-end' }}>
                            <Typography variant="caption" color="textSecondary">
                              {deviceAccess.canControl ? 'Control allowed' : 'No control'}
                            </Typography>
                            <Tooltip title="Configure access time windows">
                              <IconButton
                                size="small"
                                aria-label={`Configure time windows for ${deviceAccess.deviceName}`}
                                disabled={!usersOn || isSelf}
                                onClick={() => setTimeWindowDialog({ deviceId: deviceAccess.deviceId, deviceName: deviceAccess.deviceName })}
                              >
                                <ScheduleIcon fontSize="small" />
                              </IconButton>
                            </Tooltip>
                          </Stack>
                        </TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}
            </CardContent>
          </Card>

          <Card elevation={1} sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 3 }}>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Scene access
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
                Runnable scenes
              </Typography>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                Every scene is runnable by default. Revoke a scene to hide it from this user and block them from
                activating it. This controls who may run the scene; each device action still runs with the user&apos;s
                own device permissions.
              </Typography>

              {userSceneAccessQuery.isLoading ? (
                <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
                  <CircularProgress size={24} />
                </Box>
              ) : (userSceneAccessQuery.data ?? []).length === 0 ? (
                <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic' }}>
                  No scenes have been created yet.
                </Typography>
              ) : (
                <Table size="small">
                  <TableBody>
                    {(userSceneAccessQuery.data ?? []).map((sceneAccess) => (
                      <TableRow key={sceneAccess.sceneId}>
                        <TableCell sx={{ pl: 0 }}>
                          <Typography variant="body2" sx={{ fontWeight: 600 }}>{sceneAccess.sceneName}</Typography>
                          <Typography variant="caption" color="textSecondary">
                            {sceneAccess.canAccess ? 'Access allowed' : 'No access'}
                          </Typography>
                          {(sceneAccess.timeWindows?.length ?? 0) > 0 && (
                            <Box sx={{ mt: 0.5 }}>
                              <Chip
                                icon={<ScheduleIcon />}
                                label={`${sceneAccess.timeWindows!.length} time window${sceneAccess.timeWindows!.length > 1 ? 's' : ''}`}
                                size="small"
                                color="warning"
                                variant="outlined"
                              />
                            </Box>
                          )}
                        </TableCell>
                        <TableCell>
                          <FormControl size="small" fullWidth>
                            <Select
                              native
                              slotProps={{ input: { 'aria-label': `Scene access for ${sceneAccess.sceneName}` } }}
                              value={sceneAccess.overrideMode ?? 'none'}
                              disabled={updateSceneAccessMutation.isPending || !usersOn || isSelf}
                              onChange={(event) =>
                                updateSceneAccessMutation.mutate({
                                  sceneId: sceneAccess.sceneId,
                                  mode: event.target.value === 'none' ? null : event.target.value,
                                })
                              }
                            >
                              <option value="none">Full access</option>
                              <option value="Hidden">No access</option>
                            </Select>
                          </FormControl>
                        </TableCell>
                        <TableCell sx={{ pr: 0 }}>
                          <Stack sx={{ alignItems: 'flex-end' }}>
                            <Tooltip title="Configure access time windows">
                              <IconButton
                                size="small"
                                aria-label={`Configure time windows for scene ${sceneAccess.sceneName}`}
                                disabled={!usersOn || isSelf}
                                onClick={() => setSceneTimeWindowDialog({ sceneId: sceneAccess.sceneId, sceneName: sceneAccess.sceneName })}
                              >
                                <ScheduleIcon fontSize="small" />
                              </IconButton>
                            </Tooltip>
                          </Stack>
                        </TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}
            </CardContent>
          </Card>

          <Card elevation={1} sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 3 }}>
              <Stack
                direction="row"
                spacing={1}
                sx={{ alignItems: 'flex-start', justifyContent: 'space-between', mb: 1 }}
              >
                <Box>
                  <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                    Personal access tokens
                  </Typography>
                  <Typography variant="h6" sx={{ fontWeight: 600 }}>
                    Admin oversight
                  </Typography>
                </Box>
                <Button
                  size="small"
                  color="error"
                  variant="outlined"
                  disabled={
                    !usersOn
                    || !(tokensQuery.data ?? []).some((token) => token.revokedAtUtc === null)
                    || revokeAllTokensMutation.isPending
                  }
                  onClick={() => {
                    setTokenActionError(null)
                    setRevokeTokenDialog({ token: null, all: true })
                  }}
                >
                  Revoke all
                </Button>
              </Stack>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                Tokens are listed for break-glass review. Token plaintext is never shown. Admins
                cannot mint tokens on behalf of a user — only the user can do that from their
                own settings.
              </Typography>

              {tokensQuery.isLoading ? (
                <Box sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
                  <CircularProgress size={24} />
                </Box>
              ) : (tokensQuery.data ?? []).length === 0 ? (
                <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic' }}>
                  This user has no personal access tokens.
                </Typography>
              ) : (
                <Table size="small">
                  <TableHead>
                    <TableRow>
                      <TableCell sx={{ fontWeight: 600 }}>Name</TableCell>
                      <TableCell sx={{ fontWeight: 600 }}>Prefix</TableCell>
                      <TableCell sx={{ fontWeight: 600 }}>Created</TableCell>
                      <TableCell sx={{ fontWeight: 600 }}>Last used</TableCell>
                      <TableCell sx={{ fontWeight: 600 }}>Status</TableCell>
                      <TableCell />
                    </TableRow>
                  </TableHead>
                  <TableBody>
                    {(tokensQuery.data ?? []).map((token) => {
                      const isRevoked = token.revokedAtUtc !== null
                      const isExpired = token.expiresAtUtc !== null && new Date(token.expiresAtUtc) <= new Date()
                      let status: { label: string; color: 'success' | 'default' | 'warning' } = {
                        label: 'Active',
                        color: 'success',
                      }
                      if (isRevoked) {
                        status = { label: 'Revoked', color: 'default' }
                      } else if (isExpired) {
                        status = { label: 'Expired', color: 'warning' }
                      }
                      return (
                        <TableRow key={token.id}>
                          <TableCell>{token.name}</TableCell>
                          <TableCell sx={{ fontFamily: 'monospace' }}>{token.prefix}</TableCell>
                          <TableCell>
                            <Typography variant="caption" color="textSecondary">
                              <Timestamp value={token.createdAtUtc} fallback="—" />
                            </Typography>
                          </TableCell>
                          <TableCell>
                            <Typography variant="caption" color="textSecondary">
                              <Timestamp value={token.lastUsedAtUtc} fallback="—" />
                            </Typography>
                          </TableCell>
                          <TableCell>
                            <Chip size="small" label={status.label} color={status.color} />
                          </TableCell>
                          <TableCell sx={{ pr: 0, textAlign: 'right' }}>
                            <Tooltip title={isRevoked ? 'Already revoked' : 'Revoke token'}>
                              <span>
                                <IconButton
                                  size="small"
                                  aria-label={`Revoke ${token.name}`}
                                  disabled={!usersOn || isRevoked || revokeTokenMutation.isPending}
                                  onClick={() => {
                                    setTokenActionError(null)
                                    setRevokeTokenDialog({ token, all: false })
                                  }}
                                >
                                  <DeleteIcon fontSize="small" />
                                </IconButton>
                              </span>
                            </Tooltip>
                          </TableCell>
                        </TableRow>
                      )
                    })}
                  </TableBody>
                </Table>
              )}
              {tokenActionError !== null && (
                <Alert severity="error" sx={{ mt: 2 }}>
                  {tokenActionError}
                </Alert>
              )}
            </CardContent>
          </Card>

          <Card elevation={1} sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 3 }}>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Two-factor authentication
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
                Admin reset
              </Typography>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                Use this when {user.displayName} has lost both their authenticator device and
                their backup codes. Admins cannot enroll 2FA on a user's behalf — only the user
                can re-enroll from their own settings after the clear.
              </Typography>
              <Button
                size="small"
                color="error"
                variant="outlined"
                disabled={!usersOn || isSelf || clear2faMutation.isPending}
                onClick={() => {
                  setClear2faError(null)
                  setClear2faSuccess(false)
                  setClear2faDialogOpen(true)
                }}
              >
                Clear 2FA
              </Button>
              {clear2faSuccess && clear2faError === null && (
                <Alert severity="success" sx={{ mt: 2 }}>
                  Two-factor authentication has been cleared for this user.
                </Alert>
              )}
            </CardContent>
          </Card>

          <Card elevation={1} sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 3 }}>
              <Typography variant="overline" color="primary" sx={{ fontWeight: 600, display: 'block' }}>
                Security keys (WebAuthn)
              </Typography>
              <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
                Admin reset
              </Typography>
              <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
                Use this when {user.displayName} has lost every registered security key. Admins
                cannot enrol a security key on a user's behalf — only the user can re-enrol from
                their own settings after the clear.
              </Typography>
              <Button
                size="small"
                color="error"
                variant="outlined"
                disabled={!usersOn || isSelf || clearWebAuthnMutation.isPending}
                onClick={() => {
                  setClearWebAuthnError(null)
                  setClearWebAuthnResult(null)
                  setClearWebAuthnDialogOpen(true)
                }}
              >
                Clear all WebAuthn credentials
              </Button>
              {clearWebAuthnResult !== null && clearWebAuthnError === null && (
                <Alert severity="success" sx={{ mt: 2 }}>
                  Revoked {clearWebAuthnResult} security {clearWebAuthnResult === 1 ? 'key' : 'keys'} for this user.
                </Alert>
              )}
            </CardContent>
          </Card>
          </Stack>
        </Grid>
      </Grid>

      {timeWindowDialog !== null && (
        <TimeWindowsDialog
          open={timeWindowDialog !== null}
          onClose={() => setTimeWindowDialog(null)}
          userId={userId!}
          deviceId={timeWindowDialog.deviceId}
          deviceName={timeWindowDialog.deviceName}
        />
      )}

      {sceneTimeWindowDialog !== null && (
        <SceneTimeWindowsDialog
          open={sceneTimeWindowDialog !== null}
          onClose={() => setSceneTimeWindowDialog(null)}
          userId={userId!}
          sceneId={sceneTimeWindowDialog.sceneId}
          sceneName={sceneTimeWindowDialog.sceneName}
        />
      )}

      <Dialog
        open={revokeTokenDialog.token !== null || revokeTokenDialog.all}
        onClose={() => setRevokeTokenDialog({ token: null, all: false })}
        maxWidth="xs"
        fullWidth
      >
        <DialogTitle>{revokeTokenDialog.all ? 'Revoke all tokens' : 'Revoke token'}</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            {revokeTokenDialog.all
              ? `This will immediately invalidate every active personal access token belonging to ${user.displayName}. Any script or integration using one of those tokens will start receiving 401 responses.`
              : revokeTokenDialog.token
                ? `Revoking ${revokeTokenDialog.token.name} will immediately invalidate it. Any script or integration using this token will start receiving 401 responses.`
                : ''}
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => setRevokeTokenDialog({ token: null, all: false })}
            disabled={revokeTokenMutation.isPending || revokeAllTokensMutation.isPending}
          >
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={revokeTokenMutation.isPending || revokeAllTokensMutation.isPending}
            onClick={() => {
              if (revokeTokenDialog.all) {
                revokeAllTokensMutation.mutate()
              } else if (revokeTokenDialog.token) {
                revokeTokenMutation.mutate(revokeTokenDialog.token.id)
              }
            }}
          >
            {revokeTokenMutation.isPending || revokeAllTokensMutation.isPending ? 'Revoking…' : 'Revoke'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog
        open={clear2faDialogOpen}
        onClose={() => setClear2faDialogOpen(false)}
        maxWidth="xs"
        fullWidth
      >
        <DialogTitle>Clear 2FA</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            This will disable two-factor auth for this user. They will be able to log in with
            just their password until they re-enroll. Continue?
          </Typography>
          {clear2faError !== null && (
            <Alert severity="error" sx={{ mt: 2 }}>
              {clear2faError}
            </Alert>
          )}
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => setClear2faDialogOpen(false)}
            disabled={clear2faMutation.isPending}
          >
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={clear2faMutation.isPending}
            onClick={() => clear2faMutation.mutate()}
          >
            {clear2faMutation.isPending ? 'Clearing…' : 'Clear 2FA'}
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog
        open={clearWebAuthnDialogOpen}
        onClose={() => setClearWebAuthnDialogOpen(false)}
        maxWidth="xs"
        fullWidth
      >
        <DialogTitle>Clear all WebAuthn credentials</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            This will revoke every active security key registered to this user. They will need to
            re-enrol any keys they still have from their own settings page after the clear.
            Continue?
          </Typography>
          {clearWebAuthnError !== null && (
            <Alert severity="error" sx={{ mt: 2 }}>
              {clearWebAuthnError}
            </Alert>
          )}
        </DialogContent>
        <DialogActions>
          <Button
            onClick={() => setClearWebAuthnDialogOpen(false)}
            disabled={clearWebAuthnMutation.isPending}
          >
            Cancel
          </Button>
          <Button
            color="error"
            variant="contained"
            disabled={clearWebAuthnMutation.isPending}
            onClick={() => clearWebAuthnMutation.mutate()}
          >
            {clearWebAuthnMutation.isPending ? 'Clearing…' : 'Clear all WebAuthn'}
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
