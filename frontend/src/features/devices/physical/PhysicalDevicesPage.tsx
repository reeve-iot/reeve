import { useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Grid from '@mui/material/Grid'
import Box from '@mui/material/Box'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { ListFilters } from '../../../components/ListFilters'
import { PageHeader } from '../../../components/PageHeader'
import { apiClient } from '../../../lib/api'
import { normalizeText } from '../../../lib/format'
import { queryKeys } from '../../../lib/queryKeys'
import { PhysicalDeviceCard } from './PhysicalDeviceCard'

type AccessFilter = 'all' | 'control' | 'view-only'

const DEVICE_TYPE_OPTIONS = ['Switch', 'Light', 'Outlet', 'Sensor', 'Climate', 'Coordinator'].map((type) => ({ value: type, label: type }))
const HEALTH_OPTIONS = [
  { value: 'online', label: 'Online' },
  { value: 'degraded', label: 'Degraded' },
  { value: 'offline', label: 'Offline' },
]
const ACCESS_OPTIONS = [
  { value: 'control', label: 'Controllable' },
  { value: 'view-only', label: 'View only' },
]

export function PhysicalDevicesPage() {
  const physicalDevicesQuery = useQuery({
    queryKey: queryKeys.physicalDevices,
    queryFn: ({ signal }) => apiClient.physicalDevices.list(signal),
  })
  const roomsQuery = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  })

  const [search, setSearch] = useState('')
  const [roomId, setRoomId] = useState('all')
  const [deviceType, setDeviceType] = useState('all')
  const [health, setHealth] = useState('all')
  const [accessFilter, setAccessFilter] = useState<AccessFilter>('all')

  const rooms = roomsQuery.data ?? []
  const visibleDevices = (physicalDevicesQuery.data ?? []).filter(
    (device) => device.effectiveAccess.canView,
  )

  const filteredDevices = useMemo(() => {
    const normalizedSearch = normalizeText(search)

    return visibleDevices.filter((device) => {
      const searchFields = [device.displayName, device.externalId, device.roomName ?? '']

      const matchesSearch =
        normalizedSearch.length === 0 ||
        searchFields.map(normalizeText).some((value) => value.includes(normalizedSearch))

      const matchesRoom = roomId === 'all' || device.roomId === roomId
      const matchesType = deviceType === 'all' || device.deviceType === deviceType
      const matchesHealth = health === 'all' || normalizeText(device.health) === health
      const matchesAccess =
        accessFilter === 'all' ||
        (accessFilter === 'control' && device.effectiveAccess.canControl) ||
        (accessFilter === 'view-only' && !device.effectiveAccess.canControl)

      return matchesSearch && matchesRoom && matchesType && matchesHealth && matchesAccess
    })
  }, [accessFilter, deviceType, health, roomId, search, visibleDevices])

  if (physicalDevicesQuery.error) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="error">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            Physical device inventory is unavailable
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {physicalDevicesQuery.error.message}
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageHeader
        title="Physical devices"
        subtitle="One card per device source, each with its own health and live state."
        help="One card per device source — the individual feed a plugin reports. A device merged from two sources appears once per source, each with its own health, freshness and live state. The merged view lives under Logical devices."
      />

      <ListFilters
        search={{ value: search, onChange: setSearch, placeholder: 'Search by device, room, or external id', phonePlaceholder: 'Search devices', gridSize: { xs: 12, sm: 6, lg: 3 } }}
        fields={[
          {
            id: 'room-select', label: 'Room', value: roomId, onChange: setRoomId, allLabel: 'All rooms', gridSize: { xs: 12, sm: 6, lg: 3 },
            options: rooms.map((room) => ({ value: room.id, label: room.name })),
          },
          {
            id: 'type-select', label: 'Type', value: deviceType, onChange: setDeviceType, allLabel: 'All types', gridSize: { xs: 12, sm: 6, lg: 2 },
            options: DEVICE_TYPE_OPTIONS,
          },
          {
            id: 'health-select', label: 'Health', value: health, onChange: setHealth, allLabel: 'Any health', gridSize: { xs: 12, sm: 6, lg: 2 },
            options: HEALTH_OPTIONS,
          },
          {
            id: 'access-select', label: 'Access', value: accessFilter, onChange: (v) => setAccessFilter(v as AccessFilter), allLabel: 'Any access', gridSize: { xs: 12, sm: 6, lg: 2 },
            options: ACCESS_OPTIONS,
          },
        ]}
        clear={{ onClick: () => { setSearch(''); setRoomId('all'); setDeviceType('all'); setHealth('all'); setAccessFilter('all') } }}
      />

      {filteredDevices.length === 0 ? (
        <Paper elevation={1} sx={{ p: 4, textAlign: 'center' }}>
          <Typography variant="body1" sx={{ fontWeight: 600 }} color="textPrimary">
            No device sources match the current filters
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
            Try clearing one of the room, type, health, or access filters.
          </Typography>
        </Paper>
      ) : (
        <Grid container spacing={2}>
          {filteredDevices.map((device) => (
            <Grid key={device.deviceSourceId} size={{ xs: 12, sm: 6, xl: 4 }}>
              <PhysicalDeviceCard device={device} />
            </Grid>
          ))}
        </Grid>
      )}
    </Stack>
  )
}
