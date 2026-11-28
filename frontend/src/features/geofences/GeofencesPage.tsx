import { useMemo, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import AddLocationAltOutlinedIcon from '@mui/icons-material/AddLocationAltOutlined'
import DeleteOutlineOutlinedIcon from '@mui/icons-material/DeleteOutlineOutlined'
import EditOutlinedIcon from '@mui/icons-material/EditOutlined'
import PlaceOutlinedIcon from '@mui/icons-material/PlaceOutlined'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { CreateGeofenceRequest, GeofenceResponse, UserLocationResponse } from '../../contracts/generated/home'
import { GeofenceForm } from './GeofenceForm'
import { GeofenceMap } from './GeofenceMap'
import type { GeofenceMapPerson } from './presenceDevice'
import { PresenceDeviceFilter } from './PresenceDeviceFilter'
import { useHiddenPresenceDevices } from './useHiddenPresenceDevices'
import { useAuthStore, useCanSeeHouseholdLocations } from '../auth/authStore'
import { PageHeader } from '../../components/PageHeader'

type PageMode =
  | { kind: 'create' }
  | { kind: 'edit'; geofenceId: string }
  | null

interface DraftPreview {
  name: string
  latitude: number | null
  longitude: number | null
  radiusMeters: number | null
}

const EMPTY_GEOFENCES: GeofenceResponse[] = []

function formatCoordinates(geofence: GeofenceResponse) {
  return `${geofence.latitude.toFixed(5)}, ${geofence.longitude.toFixed(5)}`
}

const LOCATION_POLL_MS = 30_000

export function GeofencesPage() {
  const geofencesQuery = useQuery({
    queryKey: queryKeys.geofences,
    queryFn: ({ signal }) => apiClient.geofences.list(signal),
  })

  const currentUser = useAuthStore((state) => state.user)
  const hasHomeManage = currentUser?.permissions.includes('home.manage') ?? false
  const canSeeOthers = useCanSeeHouseholdLocations()

  const canManage = currentUser?.permissions.includes('geofences.manage') ?? false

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
        ?? 'Unknown',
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

  const [mode, setMode] = useState<PageMode>(null)
  const [draft, setDraft] = useState<DraftPreview>({
    name: '',
    latitude: null,
    longitude: null,
    radiusMeters: null,
  })
  const [mapDraggedRadius, setMapDraggedRadius] = useState<number | null>(null)
  const [pickedLocation, setPickedLocation] = useState<{ latitude: number; longitude: number } | null>(null)
  const [deleteTarget, setDeleteTarget] = useState<GeofenceResponse | null>(null)

  const geofences = geofencesQuery.data ?? EMPTY_GEOFENCES
  const activeGeofence = useMemo(
    () => (mode?.kind === 'edit' ? geofences.find((item) => item.id === mode.geofenceId) : undefined),
    [geofences, mode],
  )
  const effectiveMode = mode?.kind === 'edit' && !activeGeofence ? null : mode

  const createMutation = useMutation({
    mutationFn: apiClient.geofences.create,
    onSuccess: (created) => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.geofences })
      setMode({ kind: 'edit', geofenceId: created.id })
      setPickedLocation(null)
      setMapDraggedRadius(null)
    },
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, payload }: { id: string; payload: CreateGeofenceRequest }) => apiClient.geofences.update(id, payload),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.geofences })
      setPickedLocation(null)
    },
  })

  const deleteMutation = useMutation({
    mutationFn: apiClient.geofences.delete,
    onSuccess: async (_, id) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.geofences })
      setDeleteTarget(null)
      if (mode?.kind === 'edit' && mode.geofenceId === id) {
        setMode(null)
        setMapDraggedRadius(null)
      }
    },
  })

  const mutationError =
    createMutation.error?.message
    ?? updateMutation.error?.message
    ?? deleteMutation.error?.message
    ?? null

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageHeader
        title="Geofences"
        subtitle={
          canManage
            ? 'Manage named areas for presence tracking and automation triggers.'
            : 'Named areas used for presence tracking and automation triggers.'
        }
        primaryAction={
          canManage ? (
            <Button
              variant="contained"
              startIcon={<AddLocationAltOutlinedIcon />}
              onClick={() => {
                setMode({ kind: 'create' })
                setPickedLocation(null)
                setMapDraggedRadius(null)
              }}
            >
              New geofence
            </Button>
          ) : undefined
        }
      />

      {geofencesQuery.error ? <Alert severity="error">{geofencesQuery.error.message}</Alert> : null}

      <Box
        sx={{
          display: 'grid',
          gap: 3,
          gridTemplateColumns: {
            xs: '1fr',
            lg: 'minmax(0, 1.5fr) minmax(360px, 0.9fr)',
          },
          alignItems: 'start',
        }}
      >
        <Stack spacing={3}>
          <Paper variant="outlined" sx={{ p: 2.5, borderRadius: 3 }}>
            <Stack spacing={2}>
              <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 2, flexWrap: 'wrap' }}>
                <Box>
                  <Typography variant="h6" sx={{ fontWeight: 700 }}>
                    Map preview
                  </Typography>
                  <Typography variant="body2" color="textSecondary">
                    {canManage
                      ? 'Click anywhere to place the current draft. Saved geofences stay visible as circles.'
                      : 'Saved geofences are shown as circles.'}
                  </Typography>
                </Box>
                <Typography variant="caption" color="textSecondary">
                  {geofences.length} configured geofence{geofences.length === 1 ? '' : 's'}
                </Typography>
              </Box>

              <GeofenceMap
                geofences={geofences}
                selectedGeofenceId={effectiveMode?.kind === 'edit' ? effectiveMode.geofenceId : null}
                draft={draft}
                editableGeofenceId={effectiveMode?.kind === 'create' ? '__draft__' : (effectiveMode?.kind === 'edit' ? effectiveMode.geofenceId : null)}
                onSelect={canManage ? (geofenceId) => {
                  setMode({ kind: 'edit', geofenceId })
                  setPickedLocation(null)
                  setMapDraggedRadius(null)
                } : undefined}
                onPickLocation={canManage ? (location) => {
                  if (!mode) {
                    setMode({ kind: 'create' })
                  }
                  setPickedLocation(location)
                  setMapDraggedRadius(null)
                } : undefined}
                onRadiusChange={canManage ? (radiusMeters) => {
                  setMapDraggedRadius(radiusMeters)
                } : undefined}
                people={visiblePeople}
              />
              <PresenceDeviceFilter people={people} isVisible={isVisible} onToggle={toggle} />
            </Stack>
          </Paper>

          <Paper variant="outlined" sx={{ borderRadius: 3 }}>
            <Box sx={{ p: 2.5 }}>
              <Typography variant="h6" sx={{ fontWeight: 700 }}>
                Saved geofences
              </Typography>
              <Typography variant="body2" color="textSecondary">
                {canManage
                  ? 'Pick one to edit, or delete it if automations should stop reacting to that area.'
                  : 'The areas automations react to.'}
              </Typography>
            </Box>
            <Divider />

            {geofences.length === 0 && !geofencesQuery.isLoading ? (
              <Box sx={{ p: 3 }}>
                <Alert severity="info" variant="outlined">
                  {canManage
                    ? 'No geofences yet. Create one from the form or click a point on the map to start.'
                    : 'No geofences have been set up.'}
                </Alert>
              </Box>
            ) : null}

            <Stack divider={<Divider flexItem />}>
              {geofences.map((geofence) => {
                const isSelected = effectiveMode?.kind === 'edit' && effectiveMode.geofenceId === geofence.id

                return (
                  <Box
                    key={geofence.id}
                    sx={{
                      px: 2.5,
                      py: 2,
                      bgcolor: isSelected ? 'rgba(14, 165, 233, 0.08)' : 'transparent',
                    }}
                  >
                    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ justifyContent: 'space-between' }}>
                      <Box sx={{ minWidth: 0 }}>
                        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 0.5 }}>
                          <PlaceOutlinedIcon fontSize="small" color={isSelected ? 'primary' : 'action'} />
                          <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
                            {geofence.name}
                          </Typography>
                        </Stack>
                        <Typography variant="body2" color="textSecondary">
                          Radius: {geofence.radiusMeters} m
                        </Typography>
                        <Typography variant="body2" color="textSecondary">
                          Center: {formatCoordinates(geofence)}
                        </Typography>
                      </Box>

                      {canManage ? (
                        <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start', justifyContent: 'flex-end' }}>
                          <Button
                            size="small"
                            variant={isSelected ? 'contained' : 'outlined'}
                            startIcon={<EditOutlinedIcon />}
                            onClick={() => {
                              setMode({ kind: 'edit', geofenceId: geofence.id })
                              setPickedLocation(null)
                              setMapDraggedRadius(null)
                            }}
                          >
                            Edit
                          </Button>
                          <IconButton color="error" aria-label={`Delete ${geofence.name}`} onClick={() => setDeleteTarget(geofence)}>
                            <DeleteOutlineOutlinedIcon />
                          </IconButton>
                        </Stack>
                      ) : null}
                    </Stack>
                  </Box>
                )
              })}
            </Stack>
          </Paper>
        </Stack>

      {effectiveMode ? (
          <GeofenceForm
            key={effectiveMode.kind === 'edit' ? effectiveMode.geofenceId : 'create'}
            geofence={activeGeofence}
            isPending={createMutation.isPending || updateMutation.isPending}
            pickedLocation={pickedLocation}
            draftRadiusMeters={mapDraggedRadius}
            errorMessage={mutationError}
            onCancel={() => {
              setMode(null)
              setPickedLocation(null)
              setMapDraggedRadius(null)
            }}
            onSubmit={(payload) => {
              if (effectiveMode.kind === 'create') {
                createMutation.mutate(payload)
                return
              }

              updateMutation.mutate({
                id: effectiveMode.geofenceId,
                payload,
              })
            }}
            onDraftChange={setDraft}
          />
        ) : !canManage ? (
          <Paper variant="outlined" sx={{ p: 3, borderRadius: 3 }}>
            <Stack spacing={2}>
              <Typography variant="h6" sx={{ fontWeight: 700 }}>
                View only
              </Typography>
              <Typography variant="body2" color="textSecondary">
                The current role does not include geofences.manage permission, so these areas can be seen
                but not changed.
              </Typography>
            </Stack>
          </Paper>
        ) : (
          <Paper variant="outlined" sx={{ p: 3, borderRadius: 3 }}>
            <Stack spacing={2}>
              <Typography variant="h6" sx={{ fontWeight: 700 }}>
                Start editing
              </Typography>
              <Typography variant="body2" color="textSecondary">
                Choose an existing geofence or create a new one. Clicking on the map opens a draft immediately.
              </Typography>
              {mutationError ? <Alert severity="error">{mutationError}</Alert> : null}
              <Button
                variant="outlined"
                startIcon={<AddLocationAltOutlinedIcon />}
                onClick={() => {
                  setMode({ kind: 'create' })
                  setPickedLocation(null)
                  setMapDraggedRadius(null)
                }}
                sx={{ alignSelf: 'flex-start' }}
              >
                Create geofence
              </Button>
            </Stack>
          </Paper>
        )}
      </Box>

      <Dialog open={!!deleteTarget} onClose={() => setDeleteTarget(null)}>
        <DialogTitle>Delete geofence</DialogTitle>
        <DialogContent>
          <Typography variant="body2" color="textSecondary">
            Remove <strong>{deleteTarget?.name}</strong>? Automations using this geofence will stop matching it.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleteTarget(null)} color="inherit" disabled={deleteMutation.isPending}>
            Cancel
          </Button>
          <Button
            onClick={() => deleteTarget && deleteMutation.mutate(deleteTarget.id)}
            color="error"
            variant="contained"
            disabled={deleteMutation.isPending}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
