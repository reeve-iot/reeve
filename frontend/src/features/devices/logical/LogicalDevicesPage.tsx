import { memo, useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { ListFilters } from '../../../components/ListFilters'
import { PageHeader } from '../../../components/PageHeader'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Grid from '@mui/material/Grid'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import TablePagination from '@mui/material/TablePagination'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { LogicalDevice } from '../../../contracts/generated/devices'
import { USER_FACING_DEVICE_TYPES } from '../../../contracts/deviceTypes'
import { DeviceListCard } from '../components/DeviceListCard'
import { logicalDeviceCardModel } from '../components/deviceListCardModel'
import { PageTabs } from '../../layout/PageTabs'
import { LOGICAL_DEVICE_TABS } from '../../layout/pageTabsConfig'
import { basicTypedDevicesQueryOptions } from '../typedDevicesQuery'
import { getCategoryName } from '../deviceCategory'

const LogicalDeviceCard = memo(function LogicalDeviceCard({
  device,
  roomName,
  typed,
}: {
  device: LogicalDevice
  roomName: string | null
  typed: TypedDeviceSummary | undefined
}) {
  return <DeviceListCard model={logicalDeviceCardModel(device, roomName, typed)} />
})

export function LogicalDevicesPage() {
  const [search, setSearch] = useState('')
  const [roomId, setRoomId] = useState('all')
  const [deviceType, setDeviceType] = useState('all')
  const [page, setPage] = useState(0)
  const [rowsPerPage, setRowsPerPage] = useState(20)

  const filter = {
    searchTerm: search || undefined,
    roomId: roomId === 'all' ? undefined : roomId,
    deviceType: deviceType === 'all' ? undefined : deviceType,
    pageIndex: page,
    pageSize: rowsPerPage,
  }

  const listQuery = useQuery({
    queryKey: queryKeys.logicalDevices.list(filter),
    queryFn: () => apiClient.logicalDevices.list(filter),
  })
  const roomsQuery = useQuery({ queryKey: queryKeys.rooms, queryFn: ({ signal }) => apiClient.rooms.list(signal) })
  const typedDevicesQuery = useQuery(basicTypedDevicesQueryOptions)

  const rooms = roomsQuery.data ?? []
  const pagedResult = listQuery.data
  const devices = pagedResult?.items ?? []
  const totalCount = pagedResult?.totalCount ?? 0

  const roomNameById = useMemo(
    () => new Map((roomsQuery.data ?? []).map((room) => [room.id, room.name])),
    [roomsQuery.data],
  )
  const typedById = useMemo(
    () => new Map((typedDevicesQuery.data ?? []).map((typed) => [typed.id, typed])),
    [typedDevicesQuery.data],
  )

  if (listQuery.error) {
    const errorMessage = listQuery.error?.message ?? 'Unknown error'
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={LOGICAL_DEVICE_TABS} ariaLabel="Logical devices sections" />
        <Alert severity="error">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Logical devices are unavailable</Typography>
          <Typography variant="body2" color="textSecondary">{errorMessage}</Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageTabs tabs={LOGICAL_DEVICE_TABS} ariaLabel="Logical devices sections" />
      <PageHeader
        title="Logical devices"
        subtitle="One controllable device per thing, merged from several sources."
        help="Manage unified device identities across multiple sources. Logical devices aggregate multiple physical sources (e.g. Zigbee, Wi-Fi) into a single controllable entity with failover policies."
      />

      <ListFilters
        search={{
          value: search, onChange: (value) => { setSearch(value); setPage(0) },
          placeholder: 'Search by name', gridSize: { xs: 12, sm: 6, lg: 4 },
        }}
        fields={[
          {
            id: 'ld-room-select', label: 'Room', value: roomId, onChange: (value) => { setRoomId(value); setPage(0) },
            allLabel: 'All rooms', gridSize: { xs: 12, sm: 6, lg: 3 },
            options: rooms.map((room) => ({ value: room.id, label: room.name })),
          },
          {
            id: 'ld-type-select', label: 'Type', value: deviceType, onChange: (value) => { setDeviceType(value); setPage(0) },
            allLabel: 'All types', gridSize: { xs: 12, sm: 6, lg: 3 },
            options: USER_FACING_DEVICE_TYPES.map((dt) => ({ value: dt, label: getCategoryName(dt) })),
          },
        ]}
        clear={{
          onClick: () => { setSearch(''); setRoomId('all'); setDeviceType('all'); setPage(0) },
          gridSize: { xs: 12, sm: 6, lg: 2 },
        }}
      />

      {devices.length === 0 ? (
        <Paper elevation={1} sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body1" sx={{ fontWeight: 600 }} color="textPrimary">
            No logical devices match the current filters
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
            Try clearing one of the room, type, or search filters.
          </Typography>
        </Paper>
      ) : (
        <>
          <Grid container spacing={2}>
            {devices.map((device) => (
              <Grid key={device.id} size={{ xs: 12, sm: 6, xl: 4 }}>
                <LogicalDeviceCard
                  device={device}
                  roomName={device.roomId === null ? null : roomNameById.get(device.roomId) ?? null}
                  typed={typedById.get(device.id)}
                />
              </Grid>
            ))}
          </Grid>
          <TablePagination
            component="div"
            count={totalCount}
            page={page}
            onPageChange={(_, newPage) => setPage(newPage)}
            rowsPerPage={rowsPerPage}
            onRowsPerPageChange={(e) => { setRowsPerPage(Number.parseInt(e.target.value, 10)); setPage(0) }}
            rowsPerPageOptions={[10, 20, 50]}
          />
        </>
      )}
    </Stack>
  )
}
