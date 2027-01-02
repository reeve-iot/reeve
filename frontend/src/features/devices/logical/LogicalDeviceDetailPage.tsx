import { useState, useCallback } from 'react'
import { useParams, useNavigate, Link } from 'react-router-dom'
import { keepPreviousData, useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import FormControl from '@mui/material/FormControl'
import Grid from '@mui/material/Grid'
import IconButton from '@mui/material/IconButton'
import InputLabel from '@mui/material/InputLabel'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Skeleton from '@mui/material/Skeleton'
import Snackbar from '@mui/material/Snackbar'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import EditIcon from '@mui/icons-material/Edit'
import ArrowUpwardIcon from '@mui/icons-material/ArrowUpward'
import ArrowDownwardIcon from '@mui/icons-material/ArrowDownward'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { formatEnumLabel } from '../../../lib/enumLabel'
import type { DeviceSource, SourceHealth, FailoverPolicy } from '../../../contracts/generated/devices'
import { useAuthStore } from '../../auth/authStore'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { LinkedHelpersSection } from '../../helpers/LinkedHelpersSection'
import { RenameHelperWarning } from '../../helpers/RenameHelperWarning'
import { DeviceFindingsBox } from '../../alerts/DeviceFindingsBox'
import { getCategoryIcon, getCategoryName } from '../deviceCategory'
import { PluginRemovalNotices } from '../PluginRemovalNotices'
import { useLogicalRemovalNotices } from '../useRemovalNotices'
import { DeviceGlanceCard } from '../components/DeviceGlanceCard'
import { BasicDeviceActivityCard } from '../basic/BasicDeviceActivityCard'
import { useHistoryFollowsDeviceState } from '../useHistoryFollowsDeviceState'
import { DeviceHeader } from '../components/DeviceHeader'
import { DeviceTabs, type DeviceTabSpec } from '../components/DeviceTabs'
import { useDiagnosticsVisible } from '../components/useDiagnosticsVisible'
import { AverageTemperatureSection } from './AverageTemperatureSection'
import { BasicTileSection } from './BasicTileSection'
import { DeviceEventHistorySection } from './DeviceEventHistorySection'
import { TypedDeviceDiagnostics } from './TypedDeviceDiagnostics'
import { detailOf } from '../deviceStore'
import { deviceQueryOptions } from '../joinedDeviceRead'
import { TypedDeviceControls, TypedDeviceSections } from './TypedDeviceSections'
import { Timestamp } from '../../../lib/Timestamp'
import { pluralize } from '../../../lib/plural'
import { useDebouncedSearchInput } from '../../admin/useDebouncedSearchInput'

const healthColorMap: Record<SourceHealth, 'success' | 'warning' | 'error' | 'default'> = {
  Online: 'success',
  Degraded: 'warning',
  Offline: 'error',
}

function SourceRow({
  source,
  isActive,
  onPromote,
  onDetach,
  canManage,
}: {
  source: DeviceSource
  isActive: boolean
  onPromote: () => void
  onDetach: () => void
  canManage: boolean
}) {
  return (
    <ListItem
      sx={{
        border: isActive ? 2 : 1,
        borderColor: isActive ? 'primary.main' : 'divider',
        borderRadius: 1,
        mb: 1,
        flexDirection: 'column',
        alignItems: 'stretch',
      }}
    >
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1 }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, minWidth: 0 }}>
          <Typography variant="subtitle2" noWrap>{source.displayName}</Typography>
          {source.externalId !== source.displayName && (
            <Typography variant="caption" color="textSecondary" noWrap>{source.externalId}</Typography>
          )}
          {isActive && <Chip label="Primary" size="small" color="primary" />}
          <Chip label={source.health} size="small" color={healthColorMap[source.health]} variant="outlined" />
        </Box>
        <Typography variant="caption" color="textSecondary">Priority {source.priority}</Typography>
      </Box>
      <Box sx={{ display: 'flex', gap: 0.5, flexWrap: 'wrap', mt: 0.5 }}>
        {source.capabilities.map((cap) => (
          <Chip
            key={cap.capabilityKey}
            label={`${cap.displayName}${cap.isControllable ? ' ✎' : ''}`}
            size="small"
            variant="outlined"
          />
        ))}
      </Box>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', mt: 1, gap: 1 }}>
        <Typography variant="caption" color="textSecondary">
          Plugin: {source.pluginDisplayName ?? source.pluginTypeId ?? source.pluginInstanceId} · FW: {source.firmwareVersion ?? 'N/A'} · Last seen: <Timestamp value={source.lastSeenAtUtc} fallback="never" />
        </Typography>
        {canManage && (
          <Box sx={{ display: 'flex', gap: 0.5 }}>
            {!isActive && (
              <Button size="small" variant="outlined" onClick={onPromote}>Promote to primary</Button>
            )}
            <Button size="small" variant="outlined" color="error" onClick={onDetach}>Detach</Button>
          </Box>
        )}
      </Box>
    </ListItem>
  )
}

const MERGE_CANDIDATE_PAGE_SIZE = 50

function useLogicalDevicePage() {
  const { id } = useParams<{ id: string }>()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const user = useAuthStore((state) => state.user)
  const showDiagnostics = useDiagnosticsVisible()

  const [renameOpen, setRenameOpen] = useState(false)
  const [newName, setNewName] = useState('')
  const [roomOpen, setRoomOpen] = useState(false)
  const [newRoomId, setNewRoomId] = useState<string>('')
  const [mergeOpen, setMergeOpen] = useState(false)
  const [mergeSourceId, setMergeSourceId] = useState('')
  const [mutationError, setMutationError] = useState<string | null>(null)
  const [removeConfirmOpen, setRemoveConfirmOpen] = useState(false)
  const removalNotices = useLogicalRemovalNotices(id ?? '', removeConfirmOpen)
  const [removeFeedback, setRemoveFeedback] = useState<string | null>(null)

  const handleMutationError = useCallback((error: Error) => {
    setMutationError(error.message || 'An unexpected error occurred')
  }, [])

  const deviceQuery = useQuery({
    queryKey: queryKeys.logicalDevices.detail(id!),
    queryFn: () => apiClient.logicalDevices.get(id!),
    enabled: !!id,
  })
  const roomsQuery = useQuery({ queryKey: queryKeys.rooms, queryFn: ({ signal }) => apiClient.rooms.list(signal) })
  const typedQuery = useQuery({ ...deviceQueryOptions(id ?? ''), enabled: Boolean(id) })
  const historyQuery = useQuery({
    queryKey: queryKeys.deviceHistory(id ?? ''),
    queryFn: ({ signal }) => apiClient.devices.getHistory(id ?? '', undefined, undefined, signal),
    enabled: Boolean(id),
  })
  useHistoryFollowsDeviceState(typedQuery.data?.id, typedQuery.data?.canonicalState)
  const mergeSearch = useDebouncedSearchInput()
  const mergeFilter = {
    deviceType: deviceQuery.data?.deviceType,
    searchTerm: mergeSearch.debounced.trim() || undefined,
    pageSize: MERGE_CANDIDATE_PAGE_SIZE,
  }
  const listQuery = useQuery({
    queryKey: queryKeys.logicalDevices.list(mergeFilter),
    queryFn: () => apiClient.logicalDevices.list(mergeFilter),
    enabled: mergeOpen && Boolean(mergeFilter.deviceType),
    placeholderData: keepPreviousData,
  })

  const promoteMutation = useMutation({
    mutationFn: (sourceId: string) => apiClient.logicalDevices.promotePrimary(id!, sourceId),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['logical-devices'] }),
    onError: handleMutationError,
  })

  const detachMutation = useMutation({
    mutationFn: (sourceId: string) => apiClient.logicalDevices.detachSource(id!, sourceId),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['logical-devices'] }),
    onError: handleMutationError,
  })

  const failoverMutation = useMutation({
    mutationFn: (policy: FailoverPolicy) => apiClient.logicalDevices.setFailoverPolicy(id!, { policy }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['logical-devices'] }),
    onError: handleMutationError,
  })

  const renameMutation = useMutation({
    mutationFn: (friendlyName: string) => apiClient.logicalDevices.rename(id!, { friendlyName }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
      setRenameOpen(false)
    },
    onError: handleMutationError,
  })

  const assignRoomMutation = useMutation({
    mutationFn: (roomId: string | null) => apiClient.logicalDevices.assignRoom(id!, { roomId }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      setRoomOpen(false)
    },
    onError: handleMutationError,
  })

  const reorderMutation = useMutation({
    mutationFn: (orderedSourceIds: string[]) => apiClient.logicalDevices.reorderPriorities(id!, { orderedSourceIds }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['logical-devices'] }),
    onError: handleMutationError,
  })

  const mergeMutation = useMutation({
    mutationFn: (sourceLogicalDeviceId: string) => apiClient.logicalDevices.merge(id!, sourceLogicalDeviceId),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      setMergeOpen(false)
    },
    onError: handleMutationError,
  })

  const removeMutation = useMutation({
    mutationFn: () => apiClient.logicalDevices.remove(id!),
    onSuccess: () => {
      setRemoveConfirmOpen(false)
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
      void navigate('/app/logical-devices')
    },
    onError: (error: Error) => {
      setRemoveConfirmOpen(false)
      setRemoveFeedback(error.message)
    },
  })

  const device = deviceQuery.data
  const rooms = roomsQuery.data ?? []
  const typed = typedQuery.data
  const history = historyQuery.data

  const typedSurfaceError = typedQuery.error ?? historyQuery.error
  const typedSurfaceIsPending = typedQuery.isPending || historyQuery.isPending
  const typedSurface = !typedSurfaceError && typed && history ? { typed, history } : null

  const permissions = user?.permissions ?? []
  const canManage = permissions.includes('devices.manage')
  const canControl = permissions.includes('devices.control')

  return {
    id,
    showDiagnostics,
    renameOpen,
    setRenameOpen,
    newName,
    setNewName,
    roomOpen,
    setRoomOpen,
    newRoomId,
    setNewRoomId,
    mergeOpen,
    setMergeOpen,
    mergeSourceId,
    setMergeSourceId,
    mutationError,
    setMutationError,
    removeConfirmOpen,
    setRemoveConfirmOpen,
    removalNotices,
    removeFeedback,
    setRemoveFeedback,
    deviceQuery,
    typedQuery,
    historyQuery,
    mergeSearch,
    mergeFilter,
    listQuery,
    promoteMutation,
    detachMutation,
    failoverMutation,
    renameMutation,
    assignRoomMutation,
    reorderMutation,
    mergeMutation,
    removeMutation,
    device,
    rooms,
    typed,
    typedSurfaceError,
    typedSurfaceIsPending,
    typedSurface,
    canManage,
    canControl,
  }
}

type LogicalPage = ReturnType<typeof useLogicalDevicePage>
type LogicalDevice = NonNullable<LogicalPage['device']>

function renderLoadError(error: Error) {
  return (
    <Box sx={{ p: 3 }}>
      <Alert severity="error">
        <Typography variant="body2" sx={{ fontWeight: 600 }}>Failed to load logical device</Typography>
        <Typography variant="body2" color="textSecondary">{error.message}</Typography>
      </Alert>
    </Box>
  )
}

function renderLoading() {
  return (
    <Box sx={{ p: 3 }}>
      <Typography>Loading…</Typography>
    </Box>
  )
}

function moveSource(
  page: LogicalPage,
  sortedSources: DeviceSource[],
  index: number,
  neighbour: number,
) {
  const newOrder = [...sortedSources]
  const temp = newOrder[index]
  newOrder[index] = newOrder[neighbour]
  newOrder[neighbour] = temp
  page.reorderMutation.mutate(newOrder.map((s) => s.id))
}

function deriveMergeView(page: LogicalPage, device: LogicalDevice) {
  const { listQuery, mergeFilter, mergeSourceId } = page
  const mergeCandidates = (listQuery.data?.items ?? []).filter((d) => d.id !== device.id)
  const selfListed = listQuery.data?.items.some((d) => d.id === device.id) ?? false
  const selfUnlistedMatch = !selfListed
    && (!mergeFilter.searchTerm || device.friendlyName.toLowerCase().includes(mergeFilter.searchTerm.toLowerCase()))
  const unlistedMatches = listQuery.data && !listQuery.isPlaceholderData
    ? listQuery.data.totalCount - listQuery.data.items.length - (selfUnlistedMatch ? 1 : 0)
    : 0
  const mergeSourceListed = mergeCandidates.some((d) => d.id === mergeSourceId)
  return { mergeCandidates, unlistedMatches, mergeSourceListed }
}

type MergeView = ReturnType<typeof deriveMergeView>

function renderGlance(page: LogicalPage, device: LogicalDevice, activeSource: DeviceSource | undefined, roomName: string) {
  const { typed } = page
  return (
    <DeviceGlanceCard
      rows={[
        { label: 'Room', value: roomName },
        {
          label: 'Source',
          value: activeSource
            ? `${activeSource.pluginDisplayName ?? activeSource.pluginTypeId ?? activeSource.externalId} · primary`
            : 'None',
        },
        ...(device.retiredAtUtc ? [] : [{ label: 'Failover', value: formatEnumLabel(device.failoverPolicy) }]),
        ...(typed ? [{ label: 'Last seen', value: <Timestamp value={typed.lastSeenAtUtc} fallback="never" /> }] : []),
        { label: 'Updated', value: <Timestamp value={device.updatedAtUtc} fallback="never" /> },
      ]}
    />
  )
}

function renderOverviewSurface(page: LogicalPage, glance: React.ReactNode) {
  const { typedSurfaceError, typedSurfaceIsPending, typedSurface, typed, typedQuery, historyQuery } = page
  if (typedSurfaceError) {
    return (
      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 8 }}>
          <Alert
            severity="error"
            action={
              <Button
                color="inherit"
                size="small"
                onClick={() => {
                  void typedQuery.refetch()
                  void historyQuery.refetch()
                }}
              >
                Retry
              </Button>
            }
          >
            <Typography variant="body2" sx={{ fontWeight: 600 }}>Device detail is unavailable</Typography>
            <Typography variant="body2" color="textSecondary">
              {typedSurfaceError.message}
            </Typography>
          </Alert>
        </Grid>
        <Grid size={{ xs: 12, lg: 4 }}>{glance}</Grid>
      </Grid>
    )
  }
  if (typedSurfaceIsPending) {
    return (
      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 8 }}>
          <Skeleton variant="rectangular" height={300} sx={{ borderRadius: 2 }} />
        </Grid>
        <Grid size={{ xs: 12, lg: 4 }}>
          <Skeleton variant="rectangular" height={300} sx={{ borderRadius: 2 }} />
        </Grid>
      </Grid>
    )
  }
  if (!typedSurface) return null
  const side = (
    <Stack spacing={3} sx={{ height: '100%' }}>
      {glance}
      {typed ? <BasicDeviceActivityCard device={typed} /> : null}
    </Stack>
  )
  return <TypedDeviceControls typed={typedSurface.typed} glance={side} />
}

function renderOverview(page: LogicalPage, device: LogicalDevice, glance: React.ReactNode) {
  return (
    <Stack spacing={3}>
      {renderOverviewSurface(page, glance)}

      <DeviceFindingsBox deviceId={device.id} />
    </Stack>
  )
}

function renderSourcesToolbar(page: LogicalPage, device: LogicalDevice) {
  const { failoverMutation, canManage, mergeSearch, setMergeSourceId, setMergeOpen } = page
  const handleOpenMerge = () => {
    setMergeSourceId('')
    mergeSearch.setValue('')
    setMergeOpen(true)
  }
  return (
    <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 2, flexWrap: 'wrap', mb: 2 }}>
      <Typography variant="h6" component="h2">Sources ({device.sources.length})</Typography>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 2, flexWrap: 'wrap' }}>
        {!device.retiredAtUtc && (
          <FormControl size="small" sx={{ flexDirection: 'row', alignItems: 'center', gap: 1 }}>
            <Typography variant="body2" color="textSecondary" component="span" aria-hidden>Failover</Typography>
            <Select
              native
              inputProps={{ 'aria-label': 'Failover policy' }}
              value={device.failoverPolicy}
              onChange={(e) => failoverMutation.mutate(e.target.value as FailoverPolicy)}
              disabled={!canManage}
            >
              <option value="PreferPrimary">{formatEnumLabel('PreferPrimary')}</option>
              <option value="Sticky">{formatEnumLabel('Sticky')}</option>
            </Select>
          </FormControl>
        )}
        {canManage && !device.retiredAtUtc && (
          <Button variant="outlined" size="small" onClick={handleOpenMerge}>Merge with another device</Button>
        )}
      </Box>
    </Box>
  )
}

function renderPriorityControls(page: LogicalPage, sortedSources: DeviceSource[]) {
  return (
    <Box sx={{ display: 'flex', gap: 1, mt: 1 }}>
      {sortedSources.map((source, index) => (
        <Box key={source.id} sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
          <Typography variant="caption" color="textSecondary">P{source.priority}</Typography>
          {index > 0 && (
            <IconButton size="small" onClick={() => handleMoveUp(page, sortedSources, index)}>
              <ArrowUpwardIcon fontSize="inherit" />
            </IconButton>
          )}
          {index < sortedSources.length - 1 && (
            <IconButton size="small" onClick={() => handleMoveDown(page, sortedSources, index)}>
              <ArrowDownwardIcon fontSize="inherit" />
            </IconButton>
          )}
        </Box>
      ))}
    </Box>
  )
}

function handleMoveUp(page: LogicalPage, sortedSources: DeviceSource[], index: number) {
  if (index <= 0) return
  moveSource(page, sortedSources, index, index - 1)
}

function handleMoveDown(page: LogicalPage, sortedSources: DeviceSource[], index: number) {
  if (index >= sortedSources.length - 1) return
  moveSource(page, sortedSources, index, index + 1)
}

function renderSources(page: LogicalPage, device: LogicalDevice, sortedSources: DeviceSource[]) {
  const { promoteMutation, detachMutation, canManage } = page
  return (
    <Stack spacing={3}>
      <Paper elevation={1} sx={{ p: 3 }}>
        {renderSourcesToolbar(page, device)}
        <List disablePadding>
          {sortedSources.map((source) => (
            <SourceRow
              key={source.id}
              source={source}
              isActive={source.id === device.activeSourceId}
              onPromote={() => promoteMutation.mutate(source.id)}
              onDetach={() => detachMutation.mutate(source.id)}
              canManage={canManage && !device.retiredAtUtc}
            />
          ))}
          {sortedSources.length > 1 && canManage && !device.retiredAtUtc && renderPriorityControls(page, sortedSources)}
        </List>
      </Paper>
    </Stack>
  )
}

function renderSettingsTab(page: LogicalPage, device: LogicalDevice) {
  const { typedSurface, canManage } = page
  return (
    <Stack spacing={3}>
      {typedSurface && !device.retiredAtUtc ? (
        <>
          <BasicTileSection typed={typedSurface.typed} canManage={canManage} />
          <AverageTemperatureSection typed={typedSurface.typed} canManage={canManage} />
        </>
      ) : null}
      <LinkedHelpersSection deviceId={device.id} deviceName={device.friendlyName} />
    </Stack>
  )
}

function buildTabs(
  page: LogicalPage,
  device: LogicalDevice,
  overview: React.ReactNode,
  sources: React.ReactNode,
): DeviceTabSpec[] {
  const { id, typedSurface, showDiagnostics, canControl, canManage } = page
  const tabs: DeviceTabSpec[] = [
    { id: 'overview', label: 'Overview', content: overview },
    {
      id: 'history',
      label: 'History',
      content: (
        <Stack spacing={3}>
          {typedSurface ? <TypedDeviceSections logicalId={id!} /> : null}
          <DeviceEventHistorySection deviceId={device.id} device={page.typed} />
        </Stack>
      ),
    },
  ]
  if (showDiagnostics) {
    tabs.push(
      { id: 'sources', label: `Sources · ${device.sources.length}`, content: sources },
      {
        id: 'settings',
        label: 'Settings',
        content: renderSettingsTab(page, device),
      },
    )
  }
  if (showDiagnostics && typedSurface) {
    const detail = detailOf(typedSurface.typed)
    tabs.push({
      id: 'diagnostics',
      label: 'Diagnostics',
      content: detail ? (
        <TypedDeviceDiagnostics
          typed={detail}
          history={typedSurface.history}
          canSendRawCommands={canControl}
          canManage={canManage}
          logicalId={id!}
          logicalFriendlyName={device.friendlyName}
        />
      ) : (
        <Typography>Loading…</Typography>
      ),
    })
  }
  return tabs
}

function renderHeaderMenu(page: LogicalPage, device: LogicalDevice) {
  const { setNewRoomId, setRoomOpen, removeMutation, setRemoveFeedback, setRemoveConfirmOpen } = page
  return (close: () => void) => [
    <MenuItem key="room" onClick={() => { close(); setNewRoomId(device.roomId ?? ''); setRoomOpen(true) }}>
      Change room
    </MenuItem>,
    <Divider key="divider" />,
    <MenuItem
      key="remove"
      disabled={removeMutation.isPending}
      sx={{ color: 'error.main' }}
      onClick={() => { close(); setRemoveFeedback(null); setRemoveConfirmOpen(true) }}
    >
      Remove device
    </MenuItem>,
  ]
}

function renderHeader(page: LogicalPage, device: LogicalDevice, activeSource: DeviceSource | undefined, roomName: string) {
  const { typed, canManage, showDiagnostics, setNewName, setRenameOpen } = page
  return (
    <DeviceHeader
      listLabel="Logical devices"
      listTo="/app/logical-devices"
      title={device.friendlyName}
      icon={getCategoryIcon(device.deviceType, { sx: { fontSize: '2.25rem', color: 'primary.main' } })}
      titleAction={
        canManage ? (
          <IconButton
            size="small"
            aria-label={`Rename ${device.friendlyName}`}
            data-testid="device-rename-button"
            onClick={() => { setNewName(device.friendlyName); setRenameOpen(true) }}
          >
            <EditIcon sx={{ fontSize: '1.1rem' }} />
          </IconButton>
        ) : undefined
      }
      status={activeSource?.health ?? 'Unknown'}
      details={[
        ...(typed && typed.freshness.trim().toLowerCase() !== 'fresh' ? [typed.freshness] : []),
        roomName,
        getCategoryName(device.deviceType),
      ]}
      actions={
        showDiagnostics && canManage && !device.retiredAtUtc ? (
          <Button variant="outlined" color="inherit" component={Link} to="?tab=settings" replace>Edit tile</Button>
        ) : null
      }
      menu={canManage ? renderHeaderMenu(page, device) : undefined}
    />
  )
}

function renderRetiredNotice(device: LogicalDevice) {
  if (!device.retiredAtUtc) return device.retiredAtUtc
  return (
    <Alert severity="warning">
      {device.replacedByDeviceId && device.replacedByFriendlyName ? (
        <>Retired after a device-type change. Replaced by <Link to={`/app/logical-devices/${device.replacedByDeviceId}`}>{device.replacedByFriendlyName}</Link>.</>
      ) : device.replacementRemoved ? (
        <>Retired after a device-type change. Its replacement was removed.</>
      ) : (
        <>Retired after a device-type change.</>
      )}
    </Alert>
  )
}

function renderRemoveConfirm(page: LogicalPage, device: LogicalDevice) {
  const { removeConfirmOpen, removeMutation, removalNotices, setRemoveConfirmOpen } = page
  return (
    <ConfirmDialog
      open={removeConfirmOpen}
      destructive
      title="Remove device"
      message={device.retiredAtUtc
        ? 'Deleting this retired device lifts its findings and automation blocks. This action cannot be undone.'
        : 'This permanently removes the device from Reeve. This action cannot be undone.'}
      confirmLabel="Remove device"
      cancelLabel="Cancel"
      busy={removeMutation.isPending}
      onConfirm={() => removeMutation.mutate()}
      onCancel={() => setRemoveConfirmOpen(false)}
    >
      <PluginRemovalNotices notices={removalNotices} />
    </ConfirmDialog>
  )
}

function renderRenameDialog(page: LogicalPage) {
  const { id, renameOpen, setRenameOpen, newName, setNewName, renameMutation } = page
  return (
    <Dialog open={renameOpen} onClose={() => setRenameOpen(false)}>
      <DialogTitle>Rename logical device</DialogTitle>
      <DialogContent>
        <TextField
          autoFocus
          fullWidth
          label="Friendly name"
          value={newName}
          onChange={(e) => setNewName(e.target.value)}
          size="small"
          sx={{ mt: 1 }}
        />
        {id ? <RenameHelperWarning deviceId={id} /> : null}
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setRenameOpen(false)}>Cancel</Button>
        <Button onClick={() => renameMutation.mutate(newName)} disabled={!newName.trim()}>Save</Button>
      </DialogActions>
    </Dialog>
  )
}

function renderRoomDialog(page: LogicalPage) {
  const { roomOpen, setRoomOpen, newRoomId, setNewRoomId, rooms, assignRoomMutation } = page
  return (
    <Dialog open={roomOpen} onClose={() => setRoomOpen(false)}>
      <DialogTitle>Assign room</DialogTitle>
      <DialogContent>
        <FormControl fullWidth size="small" sx={{ mt: 1 }}>
          <InputLabel shrink>Room</InputLabel>
          <Select native displayEmpty value={newRoomId} onChange={(e) => setNewRoomId(e.target.value as string)} label="Room">
            <option value="">No room</option>
            {rooms.map((room) => (
              <option key={room.id} value={room.id}>{room.name}</option>
            ))}
          </Select>
        </FormControl>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setRoomOpen(false)}>Cancel</Button>
        <Button onClick={() => assignRoomMutation.mutate(newRoomId || null)}>Save</Button>
      </DialogActions>
    </Dialog>
  )
}

function renderMergeCandidates(page: LogicalPage, view: MergeView) {
  const { mergeSourceId, setMergeSourceId } = page
  const { mergeCandidates, unlistedMatches, mergeSourceListed } = view
  return (
    <>
      <FormControl fullWidth size="small">
        <InputLabel shrink>Source device</InputLabel>
        <Select native displayEmpty value={mergeSourceListed ? mergeSourceId : ''} onChange={(e) => setMergeSourceId(e.target.value as string)} label="Source device">
          <option value="">Select a device…</option>
          {mergeCandidates.map((d) => (
            <option key={d.id} value={d.id}>{d.friendlyName} ({pluralize(d.sources.length, 'source')})</option>
          ))}
        </Select>
      </FormControl>
      {unlistedMatches > 0 && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 1 }}>
          {pluralize(unlistedMatches, 'more device')} not listed; type more of the name to narrow the list.
        </Typography>
      )}
    </>
  )
}

function renderMergeBody(page: LogicalPage, device: LogicalDevice, view: MergeView) {
  const { listQuery, mergeFilter } = page
  if (listQuery.isPending) {
    return <Typography variant="body2" color="textSecondary">Loading devices…</Typography>
  }
  if (listQuery.isError) {
    return <Alert severity="error" role="alert">Could not load devices: {listQuery.error.message}</Alert>
  }
  if (view.mergeCandidates.length === 0) {
    return (
      <Typography variant="body2" color="textSecondary">
        {mergeFilter.searchTerm
          ? `No other ${device.deviceType} devices match "${mergeFilter.searchTerm}".`
          : `No other ${device.deviceType} devices available for merging.`}
      </Typography>
    )
  }
  return renderMergeCandidates(page, view)
}

function renderMergeDialog(page: LogicalPage, device: LogicalDevice) {
  const { mergeOpen, setMergeOpen, mergeSearch, mergeSourceId, mergeMutation } = page
  const view = deriveMergeView(page, device)
  return (
    <Dialog open={mergeOpen} onClose={() => setMergeOpen(false)} maxWidth="sm" fullWidth>
      <DialogTitle>Merge with Another Logical Device</DialogTitle>
      <DialogContent>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          Select a source device to merge into this one. Only devices of the same type ({device.deviceType}) are shown. The source device will be absorbed.
        </Typography>
        <TextField
          fullWidth
          size="small"
          label="Search devices"
          value={mergeSearch.value}
          onChange={(e) => mergeSearch.setValue(e.target.value)}
          sx={{ mb: 2 }}
        />
        {renderMergeBody(page, device, view)}
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setMergeOpen(false)}>Cancel</Button>
        <Button onClick={() => view.mergeSourceListed && mergeMutation.mutate(mergeSourceId)} disabled={!view.mergeSourceListed}>Merge</Button>
      </DialogActions>
    </Dialog>
  )
}

function renderLogicalDevice(page: LogicalPage, device: LogicalDevice) {
  const { rooms, mutationError, setMutationError, setRemoveFeedback, removeFeedback } = page

  const sortedSources = [...device.sources].sort((a, b) => a.priority - b.priority)
  const activeSource = device.sources.find((source) => source.id === device.activeSourceId)
  const roomName = rooms.find((r) => r.id === device.roomId)?.name ?? 'Unassigned'

  const glance = renderGlance(page, device, activeSource, roomName)
  const overview = renderOverview(page, device, glance)
  const sources = renderSources(page, device, sortedSources)
  const tabs = buildTabs(page, device, overview, sources)

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      {renderHeader(page, device, activeSource, roomName)}

      {renderRetiredNotice(device)}

      {removeFeedback ? (
        <Alert severity="error" role="alert" onClose={() => setRemoveFeedback(null)}>
          {removeFeedback}
        </Alert>
      ) : null}

      {renderRemoveConfirm(page, device)}

      <DeviceTabs tabs={tabs} />

      <Snackbar
        open={mutationError !== null}
        autoHideDuration={6000}
        onClose={() => setMutationError(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert severity="error" onClose={() => setMutationError(null)} variant="filled">
          {mutationError}
        </Alert>
      </Snackbar>

      {renderRenameDialog(page)}

      {renderRoomDialog(page)}

      {renderMergeDialog(page, device)}
    </Stack>
  )
}

export function LogicalDeviceDetailPage() {
  const page = useLogicalDevicePage()
  const { deviceQuery, device } = page

  if (deviceQuery.error) return renderLoadError(deviceQuery.error)

  if (!device) return renderLoading()

  return renderLogicalDevice(page, device)
}
