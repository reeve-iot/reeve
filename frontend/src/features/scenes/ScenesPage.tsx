import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Box,
  Typography,
  Button,
  Grid,
  Skeleton,
  Alert,
  Snackbar,
  Paper
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { OPEN_EDITOR_PARAM } from '../alerts/findingLinks'
import { useInvalidateOnModelFindings } from '../alerts/useInvalidateOnModelFindings'
import { contentWidthSx } from '../../components/contentWidth'
import { PageHeader } from '../../components/PageHeader'
import { SceneCard } from './SceneCard'
import { SceneForm } from './SceneForm'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Dependents } from '../../components/Dependents'
import type { UpdateSceneRequest } from '../../contracts/generated/automations'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useHasAnyPermission } from '../auth/authStore'
import { describeSceneActivation, type SceneActivationNotice } from './sceneActivationNotice'

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

function renderEmptyScenes(canManage: boolean, onCreate: () => void) {
  return (
  <Paper variant="outlined" sx={{ p: 8, textAlign: 'center', bgcolor: 'background.default' }}>
    <Typography variant="h6" color="textSecondary" gutterBottom>
      No scenes yet
    </Typography>
    <Typography variant="body2" color="textSecondary" sx={{ mb: canManage ? 3 : 0 }}>
      {canManage
        ? 'Create your first scene to control multiple devices at once.'
        : 'Scenes set up for your home will appear here.'}
    </Typography>
    {canManage && (
      <Button variant="outlined" startIcon={<AddIcon />} onClick={onCreate}>
        Create your first scene
      </Button>
    )}
  </Paper>
  )
}

export function ScenesPage() {
  const [searchParams, setSearchParams] = useSearchParams()
  const canManage = useHasAnyPermission('scenes.manage')
  const requestedSceneId = canManage ? searchParams.get(OPEN_EDITOR_PARAM) : null
  const [isFormOpen, setIsFormOpen] = useState(requestedSceneId !== null)
  const [editingSceneId, setEditingSceneId] = useState<string | null>(requestedSceneId)
  const [deleteConfirmId, setDeleteConfirmId] = useState<string | null>(null)
  const [activationOutcome, setActivationOutcome] = useState<{ sceneId: string; notice: SceneActivationNotice } | null>(null)
  const [snackbar, setSnackbar] = useState<{ open: boolean; message: string; severity: 'success' | 'error' | 'warning' }>({
    open: false,
    message: '',
    severity: 'success'
  })

  const scenesQuery = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
  })

  const devicesQuery = useQuery(typedDevicesQueryOptions)

  useInvalidateOnModelFindings([queryKeys.scenes, queryKeys.scene(editingSceneId ?? '')], ['scene'])

  const sceneDetailQuery = useQuery({
    queryKey: queryKeys.scene(editingSceneId ?? ''),
    queryFn: () => apiClient.scenes.get(editingSceneId!),
    enabled: !!editingSceneId,
  })

  const closeForm = () => {
    setIsFormOpen(false)
    setEditingSceneId(null)
    if (searchParams.has(OPEN_EDITOR_PARAM)) setSearchParams({}, { replace: true })
  }

  const activateMutation = useMutation({
    mutationFn: apiClient.scenes.activate,
    onMutate: () => setActivationOutcome(null),
    onSuccess: (result, sceneId) => {
      setActivationOutcome({ sceneId, notice: describeSceneActivation(result, 'operator') })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
    },
    onError: (error: unknown, sceneId) => {
      const message = errorText(error)
      setActivationOutcome({ sceneId, notice: { message: `Failed to activate scene: ${message}`, severity: 'error' } })
    }
  })

  const toggleEnabledMutation = useMutation({
    mutationFn: ({ id, enabled }: { id: string; enabled: boolean }) =>
      apiClient.scenes.setEnabled(id, enabled),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
    }
  })

  const createMutation = useMutation({
    mutationFn: apiClient.scenes.create,
    onSuccess: () => {
      setSnackbar({ open: true, message: 'Scene created successfully', severity: 'success' })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
      closeForm()
    },
    onError: (error: unknown) => {
      const message = errorText(error)
      setSnackbar({ open: true, message: `Failed to create scene: ${message}`, severity: 'error' })
    }
  })

  const updateMutation = useMutation({
    mutationFn: (payload: UpdateSceneRequest) =>
      apiClient.scenes.update(editingSceneId!, payload),
    onSuccess: () => {
      setSnackbar({ open: true, message: 'Scene updated successfully', severity: 'success' })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scene(editingSceneId!) })
      closeForm()
    },
    onError: (error: unknown) => {
      const message = errorText(error)
      setSnackbar({ open: true, message: `Failed to update scene: ${message}`, severity: 'error' })
    }
  })

  const deleteMutation = useMutation({
    mutationFn: apiClient.scenes.delete,
    onSuccess: () => {
      setSnackbar({ open: true, message: 'Scene deleted successfully', severity: 'success' })
      void queryClient.invalidateQueries({ queryKey: queryKeys.scenes })
    },
    onError: (error: unknown) => {
      const message = errorText(error)
      setSnackbar({ open: true, message: `Failed to delete scene: ${message}`, severity: 'error' })
    }
  })

  const handleCreateClick = () => {
    setEditingSceneId(null)
    setIsFormOpen(true)
  }

  const handleEditClick = (id: string) => {
    setEditingSceneId(id)
    setIsFormOpen(true)
  }

  const handleSave = (formData: UpdateSceneRequest) => {
    if (editingSceneId) {
      updateMutation.mutate(formData)
    } else {
      createMutation.mutate(formData)
    }
  }

  const isLoading = scenesQuery.isLoading || devicesQuery.isLoading

  return (
    <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="Scenes"
          subtitle="Set several devices to saved states in one click."
          primaryAction={
            canManage ? (
              <Button variant="contained" startIcon={<AddIcon />} onClick={handleCreateClick}>
                New scene
              </Button>
            ) : undefined
          }
        />
      </Box>

      {isLoading ? (
        <Grid container spacing={3}>
          {[1, 2, 3, 4].map((i) => (
            <Grid size={{ xs: 12, sm: 6, md: 4, lg: 3 }} key={i}>
              <Skeleton variant="rectangular" height={160} sx={{ borderRadius: 2 }} />
            </Grid>
          ))}
        </Grid>
      ) : scenesQuery.isError ? (
        <Alert severity="error">Failed to load scenes: {scenesQuery.error.message}</Alert>
      ) : scenesQuery.data?.length === 0 ? (
        renderEmptyScenes(canManage, handleCreateClick)
      ) : (
        <Grid container spacing={3}>
          {scenesQuery.data?.map((scene) => (
            <Grid size={{ xs: 12, sm: 6, md: 4, lg: 3 }} key={scene.id}>
              <SceneCard
                scene={scene}
                canManage={canManage}
                onActivate={(id) => activateMutation.mutate(id)}
                activationOutcome={activationOutcome?.sceneId === scene.id ? activationOutcome.notice : null}
                onEdit={handleEditClick}
                onDelete={(id) => setDeleteConfirmId(id)}
                onToggleEnabled={(id, enabled) => toggleEnabledMutation.mutate({ id, enabled })}
              />
            </Grid>
          ))}
        </Grid>
      )}

      <SceneForm
        open={isFormOpen}
        onClose={closeForm}
        onSave={handleSave}
        scene={sceneDetailQuery.data}
        editing={editingSceneId !== null}
        loadFailed={sceneDetailQuery.isError}
        devices={devicesQuery.data || []}
        isSaving={createMutation.isPending || updateMutation.isPending}
        saveError={(createMutation.error ?? updateMutation.error ?? null) as Error | null}
      />

      <ConfirmDialog
        open={!!deleteConfirmId}
        title="Delete scene"
        message="Are you sure you want to delete this scene?"
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirmId) {
            deleteMutation.mutate(deleteConfirmId)
          }
          setDeleteConfirmId(null)
        }}
        onCancel={() => setDeleteConfirmId(null)}
      >
        {deleteConfirmId ? <Dependents object="scene" id={deleteConfirmId} /> : null}
      </ConfirmDialog>

      <Snackbar
        open={snackbar.open}
        autoHideDuration={4000}
        onClose={() => setSnackbar({ ...snackbar, open: false })}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
      >
        <Alert onClose={() => setSnackbar({ ...snackbar, open: false })} severity={snackbar.severity} variant="filled">
          {snackbar.message}
        </Alert>
      </Snackbar>
    </Box>
  )
}
