import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'

import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { UserLocationResponse } from '../../contracts/generated/home'
import { useAuthStore, useCanSeeHouseholdLocations } from '../auth/authStore'
import { GeofenceMap } from './GeofenceMap'
import type { GeofenceMapPerson } from './presenceDevice'
import { PresenceDeviceFilter } from './PresenceDeviceFilter'
import { useHiddenPresenceDevices } from './useHiddenPresenceDevices'
import { PageHeader } from '../../components/PageHeader'

const PAGE_TITLE = 'Map'
const PAGE_SUBTITLE = 'Where everyone is right now.'
const LOADING_LABEL = 'Loading the map'
const ERROR_LABEL = 'The map could not be loaded.'
const EMPTY_TITLE = 'No locations to show yet'
const EMPTY_BODY = 'A phone appears here once it has shared its location with the home.'
const UNKNOWN_PERSON = 'Unknown'

const LOCATION_POLL_MS = 30_000

export function BasicMapPage() {
  const currentUser = useAuthStore((state) => state.user)
  const hasHomeManage = currentUser?.permissions.includes('home.manage') ?? false
  const canSeeOthers = useCanSeeHouseholdLocations()

  const geofencesQuery = useQuery({
    queryKey: queryKeys.geofences,
    queryFn: ({ signal }) => apiClient.geofences.list(signal),
    retry: false,
  })

  const usersQuery = useQuery({
    queryKey: queryKeys.users,
    queryFn: () => apiClient.admin.getUsers(),
    enabled: hasHomeManage,
    retry: false,
  })

  const latestLocationsQuery = useQuery<UserLocationResponse[] | UserLocationResponse>({
    queryKey: canSeeOthers ? queryKeys.locations.usersLatest : queryKeys.locations.myDevicesLatest,
    queryFn: () =>
      canSeeOthers ? apiClient.locations.getUsersLatest() : apiClient.locations.getMyDevicesLatest(),
    refetchInterval: LOCATION_POLL_MS,
    retry: false,
  })

  const people = useMemo<GeofenceMapPerson[]>(() => {
    const data = latestLocationsQuery.data
    if (!data) return []
    const fixes: UserLocationResponse[] = Array.isArray(data) ? data : [data]
    const namesById = new Map((usersQuery.data ?? []).map((user) => [user.id, user.displayName]))
    return fixes.map((fix) => ({
      deviceId: fix.logicalDeviceId ?? `${fix.userId}:${fix.deviceKind}:${fix.reporterLabel ?? ''}`,
      deviceLabel: fix.deviceLabel,
      userId: fix.userId,
      displayName:
        namesById.get(fix.userId)
        ?? (fix.userId === currentUser?.id ? currentUser.displayName : null)
        ?? UNKNOWN_PERSON,
      latitude: fix.latitude,
      longitude: fix.longitude,
      accuracy: fix.accuracy,
      recordedAtUtc: fix.recordedAtUtc,
    }))
  }, [latestLocationsQuery.data, usersQuery.data, currentUser])

  const { isVisible, toggle } = useHiddenPresenceDevices(currentUser?.id)
  const visiblePeople = useMemo(
    () => people.filter((person) => isVisible(person.deviceId)),
    [people, isVisible],
  )

  const geofences = geofencesQuery.data ?? []

  const isPending = latestLocationsQuery.isPending
  const isFailed = latestLocationsQuery.isLoadingError
  const isEmpty = !isPending && !isFailed && people.length === 0

  return (
    <Box
      sx={{
        p: { xs: 2, sm: 3 },
        height: { xs: 'calc(100dvh - 64px - var(--reeve-bottom-nav-height, 0px))', lg: '100dvh' },
        display: 'flex',
        flexDirection: 'column',
        minHeight: 0,
      }}
    >
      <Box sx={{ mb: 3 }}>
        <PageHeader title={PAGE_TITLE} subtitle={PAGE_SUBTITLE} />
      </Box>

      {isPending && (
        <Box sx={{ display: 'flex', justifyContent: 'center', py: 8 }}>
          <CircularProgress aria-label={LOADING_LABEL} />
        </Box>
      )}

      {isFailed && <Alert severity="error">{ERROR_LABEL}</Alert>}

      {isEmpty && (
        <Paper variant="outlined" sx={{ p: 6, textAlign: 'center', bgcolor: 'background.default' }}>
          <Typography variant="h6" color="textSecondary" gutterBottom>
            {EMPTY_TITLE}
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {EMPTY_BODY}
          </Typography>
        </Paper>
      )}

      {!isPending && !isFailed && !isEmpty && (
        <Box
          data-testid="basic-map"
          sx={{ flex: 1, minHeight: 320, borderRadius: 2, overflow: 'hidden' }}
        >
          <GeofenceMap geofences={geofences} people={visiblePeople} height="100%" />
        </Box>
      )}

      {!isPending && !isFailed && !isEmpty && (
        <Box sx={{ pt: 1.5, flexShrink: 0 }}>
          <PresenceDeviceFilter people={people} isVisible={isVisible} onToggle={toggle} />
        </Box>
      )}
    </Box>
  )
}
