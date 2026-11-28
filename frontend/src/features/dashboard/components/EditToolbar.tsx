import React, { useState } from 'react'
import { Paper, Button, Box, Chip, Fade, Tooltip, Snackbar, Alert } from '@mui/material'
import SaveIcon from '@mui/icons-material/Save'
import CloseIcon from '@mui/icons-material/Close'
import PublishIcon from '@mui/icons-material/Publish'
import { useDashboardStore } from '../store/dashboardStore'
import { useEditMode } from '../hooks/useEditMode'
import { useSaveDashboard, type DashboardType } from '../hooks/useSaveDashboard'
import { usePublishDashboard } from '../hooks/usePublishDashboard'
import { useAuthStore } from '../../auth/authStore'
import { useUnsavedChanges } from '../../../lib/useUnsavedChanges.tsx'
import { ConfirmDialog as AppConfirmDialog } from '../../ui/ConfirmDialog'

interface EditToolbarProps {
  dashboardId: string
  type: DashboardType
}

export const EditToolbar: React.FC<EditToolbarProps> = ({ dashboardId, type }) => {
  const { isEditMode, exitEditMode } = useEditMode()
  const isDirty = useDashboardStore((state) => state.isDirty)
  const draftDefinition = useDashboardStore((state) => state.draftDefinition)
  const user = useAuthStore((state) => state.user)
  const [publishConfirmOpen, setPublishConfirmOpen] = useState(false)
  const [exitConfirmOpen, setExitConfirmOpen] = useState(false)

  const { save, isSaving } = useSaveDashboard(dashboardId, type)
  const { publish, isPublishing, publishError, resetPublish } = usePublishDashboard()

  const { ConfirmDialog } = useUnsavedChanges(isEditMode && isDirty, { context: 'dashboard' })

  const handleSave = async () => {
    if (draftDefinition) {
      await save(draftDefinition)
    }
  }

  const handlePublish = () => {
    setPublishConfirmOpen(true)
  }

  const handleExit = () => {
    if (isDirty) {
      setExitConfirmOpen(true)
    } else {
      exitEditMode()
    }
  }

  const canPublish = type === 'personal' && (user?.permissions.includes('dashboards.manage') ?? false)

  return (
    <>
    <Fade in={isEditMode}>
      <Paper
        elevation={6}
        sx={{
          position: 'fixed',
          bottom: 24,
          left: '50%',
          transform: 'translateX(-50%)',
          display: 'flex',
          alignItems: 'center',
          gap: 2,
          p: 1,
          px: 2,
          borderRadius: 8,
          zIndex: 1300,
        }}
      >
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <Chip
            label={isDirty ? 'Unsaved changes' : 'Saved'}
            color={isDirty ? 'warning' : 'success'}
            size="small"
            variant="outlined"
          />
        </Box>

        <Button
          variant="contained"
          size="small"
          startIcon={<SaveIcon />}
          onClick={handleSave}
          disabled={!isDirty || isSaving}
        >
          {isSaving ? 'Saving...' : 'Save'}
        </Button>

        {canPublish && (
          <Tooltip title="Publish this dashboard to the shared pool">
            <Button
              variant="outlined"
              size="small"
              startIcon={<PublishIcon />}
              onClick={handlePublish}
              disabled={isDirty || isPublishing}
              color="primary"
            >
              {isPublishing ? 'Publishing...' : 'Publish'}
            </Button>
          </Tooltip>
        )}

        <Button
          variant="outlined"
          size="small"
          startIcon={<CloseIcon />}
          onClick={handleExit}
          color="inherit"
        >
          Exit
        </Button>
      </Paper>
    </Fade>

    <Snackbar
      open={publishError !== null}
      autoHideDuration={6000}
      onClose={resetPublish}
      anchorOrigin={{ vertical: 'bottom', horizontal: 'center' }}
    >
      <Alert onClose={resetPublish} severity="error" variant="filled">
        {publishError instanceof Error ? publishError.message : 'Failed to publish dashboard'}
      </Alert>
    </Snackbar>

    <ConfirmDialog />

    <AppConfirmDialog
      open={publishConfirmOpen}
      title="Publish dashboard"
      message="Are you sure you want to publish this dashboard as shared? It will be accessible to all users."
      confirmLabel="Publish"
      destructive={false}
      onConfirm={() => {
        setPublishConfirmOpen(false)
        publish(dashboardId, exitEditMode)
      }}
      onCancel={() => setPublishConfirmOpen(false)}
    />

    <AppConfirmDialog
      open={exitConfirmOpen}
      title="Discard unsaved changes?"
      message="You have unsaved changes to this dashboard. Exiting now will discard them, including any widgets you just added."
      confirmLabel="Discard & exit"
      cancelLabel="Keep editing"
      destructive
      onConfirm={() => {
        setExitConfirmOpen(false)
        exitEditMode()
      }}
      onCancel={() => setExitConfirmOpen(false)}
    />
    </>
  )
}
