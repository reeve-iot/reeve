import { useEffect, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Chip from '@mui/material/Chip'
import Grid from '@mui/material/Grid'
import Paper from '@mui/material/Paper'
import Skeleton from '@mui/material/Skeleton'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import ChildFriendlyOutlinedIcon from '@mui/icons-material/ChildFriendlyOutlined'
import DeleteOutlineIcon from '@mui/icons-material/DeleteOutlined'
import EditOutlinedIcon from '@mui/icons-material/EditOutlined'
import PeopleOutlinedIcon from '@mui/icons-material/PeopleOutlined'

import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { ApiError } from '../../lib/http'
import { useAuthStore } from '../auth/authStore'
import { OPEN_EDITOR_PARAM } from '../alerts/findingLinks'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import type { BabyMonitorProfileRequest } from '../../contracts/babyMonitorContracts'
import type { BabyMonitorProfile } from '../../contracts/generated/home'
import { BabyMonitorProfileDialog } from './BabyMonitorProfileDialog'
import { emptyForm, formFromProfile } from './babyMonitorForm'
import { PageHeader } from '../../components/PageHeader'
import { useSeedQuery } from '../../lib/useSeedQuery'
import { RetryButton } from '../../components/RetryButton'

function LiveSessions({ profileId, headingId }: { profileId: string; headingId: string }) {
  const query = useQuery({
    queryKey: queryKeys.babyMonitorLiveSessions(profileId),
    queryFn: ({ signal }) => apiClient.babyMonitor.liveSessions(profileId, signal),
    refetchInterval: 15_000,
    retry: false,
  })

  if (query.isError) {
    const unavailable = query.error instanceof ApiError && query.error.status === 503
    return (
      <Alert severity="warning" variant="outlined" sx={{ mt: 0.5, py: 0, alignItems: 'center' }}>
        {unavailable ? 'Live sessions unavailable' : 'Could not load the live sessions'}
      </Alert>
    )
  }
  if (!query.data) {
    return <Skeleton variant="text" width="60%" role="status" aria-label="Loading live sessions" />
  }
  if (query.data.length === 0) {
    return <Typography variant="body2" sx={{ fontStyle: 'italic', color: 'text.secondary' }}>Nobody is watching</Typography>
  }

  return (
    <Stack component="ul" aria-labelledby={headingId} sx={{ m: 0, p: 0, listStyle: 'none' }}>
      {query.data.map((session) => (
        <Typography key={session.sessionId} component="li" variant="body2" sx={{ overflowWrap: 'anywhere' }}>
          {session.userDisplayName} · <Box component="span" sx={{ whiteSpace: 'nowrap' }}>phone …{session.deviceTag}</Box>
        </Typography>
      ))}
    </Stack>
  )
}

type Editing = { mode: 'create' } | { mode: 'edit'; profile: BabyMonitorProfile } | null

function profileDialogProps(shown: NonNullable<Editing>, currentUserId: string) {
  return {
    title: shown.mode === 'edit' ? `Edit ${shown.profile.name}` : 'New baby monitor profile',
    profileId: shown.mode === 'edit' ? shown.profile.id : undefined,
    initial: shown.mode === 'edit' ? formFromProfile(shown.profile) : emptyForm(currentUserId),
    knownMembers: shown.mode === 'edit' ? shown.profile.members : [],
    cameraRemoved: shown.mode === 'edit' && shown.profile.cameraDeviceId === null,
  }
}

function saveErrorMessage(isError: boolean, error: unknown): string | null {
  if (!isError) return null
  return error instanceof Error ? error.message : 'Could not save.'
}

function isBabyMonitorDisabled(error: unknown): boolean {
  return error instanceof ApiError && error.errorCode === 'baby-monitor-disabled'
}

function renderProfileCard(profile: BabyMonitorProfile, onEdit: () => void, onDelete: () => void) {
  return (
    <Grid size={{ xs: 12, sm: 6, lg: 4 }} key={profile.id}>
      <Card variant="outlined" sx={{ height: '100%', display: 'flex', flexDirection: 'column' }}>
        <CardContent sx={{ flexGrow: 1 }}>
          <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center', mb: 1.5 }}>
            <Box sx={{ bgcolor: 'action.hover', p: 1, borderRadius: 2, display: 'flex', color: 'action.active' }}>
              <ChildFriendlyOutlinedIcon />
            </Box>
            <Box sx={{ minWidth: 0 }}>
              <Typography variant="subtitle1" component="h3" sx={{ fontWeight: 700, lineHeight: 1.2, overflowWrap: 'anywhere' }}>
                {profile.name}
              </Typography>
              <Typography variant="caption" color="textSecondary">
                {profile.cameraName ?? 'Camera unavailable'}
              </Typography>
            </Box>
          </Stack>
          {profile.modelFindingCount > 0 ? (
            <Alert severity="warning" sx={{ mb: 1.5 }}>The camera was replaced — choose a camera.</Alert>
          ) : null}
          <Stack direction="row" useFlexGap sx={{ flexWrap: 'wrap', gap: 0.75, mb: 1.5 }}>
            {profile.soundClasses.map((sound) => (
              <Chip key={sound} label={sound} size="small" variant="outlined" />
            ))}
            {profile.motionEnabled ? (
              <Chip label={`motion ≥ ${profile.motionMinSeconds}s`} size="small" variant="outlined" />
            ) : null}
          </Stack>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'flex-start', color: 'text.secondary' }}>
            <PeopleOutlinedIcon fontSize="small" />
            <Typography variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere' }}>
              {profile.members.map((member) => member.displayName).join(', ') || 'No members'}
            </Typography>
          </Stack>
          <Typography variant="subtitle2" component="h4" id={`live-sessions-${profile.id}`} sx={{ mt: 1.5 }}>
            Watching now
          </Typography>
          <LiveSessions profileId={profile.id} headingId={`live-sessions-${profile.id}`} />
        </CardContent>
        <Stack direction="row" spacing={1} sx={{ p: 2, pt: 0 }}>
          <Button
            size="small"
            variant="outlined"
            startIcon={<EditOutlinedIcon />}
            onClick={onEdit}
          >
            Edit
          </Button>
          <Button
            size="small"
            color="error"
            startIcon={<DeleteOutlineIcon />}
            onClick={onDelete}
          >
            Delete
          </Button>
        </Stack>
      </Card>
    </Grid>
  )
}

export function BabyMonitorPage() {
  const user = useAuthStore((s) => s.user)
  const enabled = user?.features?.babyMonitor ?? false
  const [editing, setEditing] = useState<Editing>(null)
  const [deleteTarget, setDeleteTarget] = useState<BabyMonitorProfile | null>(null)
  const [deleteError, setDeleteError] = useState<string | null>(null)
  const [disabledElsewhere, setDisabledElsewhere] = useState(false)

  const refreshCurrentUser = () => {
    void apiClient.auth
      .me()
      .then((userResponse) => useAuthStore.getState().updateCurrentUser(userResponse))
      .catch(() => undefined)
  }

  const profilesQuery = useSeedQuery({
    queryKey: queryKeys.babyMonitorProfiles,
    queryFn: ({ signal }) => apiClient.babyMonitor.list(signal),
    enabled,
  })
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedProfile = profilesQuery.data?.find((profile) => profile.id === searchParams.get(OPEN_EDITOR_PARAM))
  const shown: Editing = editing ?? (requestedProfile ? { mode: 'edit', profile: requestedProfile } : null)
  const closeEditor = () => {
    setEditing(null)
    if (searchParams.has(OPEN_EDITOR_PARAM)) setSearchParams({}, { replace: true })
  }
  const invalidate = () => queryClient.invalidateQueries({ queryKey: queryKeys.babyMonitorProfiles })
  const saveMutation = useMutation({
    mutationFn: (request: BabyMonitorProfileRequest) =>
      shown?.mode === 'edit'
        ? apiClient.babyMonitor.update(shown.profile.id, request)
        : apiClient.babyMonitor.create(request),
    onSuccess: (saved) => {
      queryClient.setQueryData<BabyMonitorProfile[]>(queryKeys.babyMonitorProfiles, (held) =>
        held && (held.some((profile) => profile.id === saved.id)
          ? held.map((profile) => (profile.id === saved.id ? saved : profile))
          : [...held, saved]))
      closeEditor()
    },
    onError: (mutationError) => {
      if (isBabyMonitorDisabled(mutationError)) {
        setDisabledElsewhere(true)
        refreshCurrentUser()
        return
      }
      if (mutationError instanceof ApiError && mutationError.status === 409) {
        void invalidate()
      }
    },
  })
  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.babyMonitor.delete(id),
    onSuccess: (_result, id) => {
      queryClient.setQueryData<BabyMonitorProfile[]>(queryKeys.babyMonitorProfiles, (held) => held?.filter((profile) => profile.id !== id))
      setDeleteTarget(null)
      setDeleteError(null)
    },
    onError: (mutationError) => {
      if (isBabyMonitorDisabled(mutationError)) {
        setDisabledElsewhere(true)
        refreshCurrentUser()
        setDeleteTarget(null)
        return
      }
      setDeleteError(mutationError instanceof Error ? mutationError.message : 'Could not delete the profile.')
      setDeleteTarget(null)
    },
  })

  const profilesDisabledElsewhere = isBabyMonitorDisabled(profilesQuery.error)
  useEffect(() => {
    if (profilesDisabledElsewhere) refreshCurrentUser()
  }, [profilesDisabledElsewhere, profilesQuery.error])

  if (!enabled) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="info">The baby monitor is turned off. Turn it on in Home settings.</Alert>
      </Box>
    )
  }

  if (disabledElsewhere || profilesDisabledElsewhere) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="info">The baby monitor was turned off for this home.</Alert>
      </Box>
    )
  }

  const openCreate = () => { saveMutation.reset(); setEditing({ mode: 'create' }) }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageHeader
        title="Baby monitor"
        subtitle="Turn a camera into a baby monitor with its own sound and motion alerts."
        help="Choose the sounds and motion that raise an alert, and who can start it."
        primaryAction={
          <Button variant="contained" startIcon={<AddIcon />} onClick={openCreate}>
            New profile
          </Button>
        }
      />

      {profilesQuery.isError ? <Alert severity="error" action={<RetryButton onRetry={profilesQuery.refetch} />}>Could not load the profiles.</Alert> : null}
      {deleteError ? <Alert severity="error">{deleteError}</Alert> : null}

      {profilesQuery.isLoading ? (
        <Grid container spacing={3} role="status" aria-label="Loading profiles">
          {[1, 2, 3].map((i) => (
            <Grid size={{ xs: 12, sm: 6, lg: 4 }} key={i}>
              <Skeleton variant="rectangular" height={160} sx={{ borderRadius: 2 }} />
            </Grid>
          ))}
        </Grid>
      ) : null}

      {profilesQuery.data?.length === 0 ? (
        <Paper variant="outlined" sx={{ p: { xs: 3, sm: 6 }, textAlign: 'center' }}>
          <Typography variant="h6" color="textSecondary" gutterBottom>
            No profiles yet
          </Typography>
          <Typography variant="body2" color="textSecondary" sx={{ mb: 3 }}>
            Create one profile per monitored room.
          </Typography>
          <Button variant="outlined" startIcon={<AddIcon />} onClick={openCreate}>
            Create your first profile
          </Button>
        </Paper>
      ) : null}

      {profilesQuery.data && profilesQuery.data.length > 0 ? (
        <Grid container spacing={3}>
          {profilesQuery.data.map((profile) =>
            renderProfileCard(
              profile,
              () => { saveMutation.reset(); setEditing({ mode: 'edit', profile }) },
              () => { setDeleteError(null); setDeleteTarget(profile) },
            ),
          )}
        </Grid>
      ) : null}
      {shown ? (
        <BabyMonitorProfileDialog
          {...profileDialogProps(shown, user?.id ?? '')}
          saving={saveMutation.isPending}
          error={saveErrorMessage(saveMutation.isError, saveMutation.error)}
          onCancel={closeEditor}
          onSave={(request) => saveMutation.mutate(request)}
        />
      ) : null}
      <ConfirmDialog
        open={deleteTarget !== null}
        title="Delete profile"
        message={`Are you sure you want to delete "${deleteTarget?.name ?? ''}"?`}
        confirmLabel="Delete"
        destructive
        busy={deleteMutation.isPending}
        onConfirm={() => { if (deleteTarget) deleteMutation.mutate(deleteTarget.id) }}
        onCancel={() => setDeleteTarget(null)}
      />
    </Stack>
  )
}
