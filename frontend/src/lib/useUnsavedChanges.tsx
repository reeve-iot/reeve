import { useEffect, useCallback } from 'react'
import { useBlocker } from 'react-router-dom'
import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  Typography,
} from '@mui/material'

interface UseUnsavedChangesOptions {
  context?: string
}

export function useUnsavedChanges(
  isDirty: boolean,
  { context = 'editor' }: UseUnsavedChangesOptions = {},
) {
  useEffect(() => {
    if (!isDirty) return
    const handler = (e: BeforeUnloadEvent) => {
      e.preventDefault()
      e.returnValue = ''
    }
    window.addEventListener('beforeunload', handler)
    return () => window.removeEventListener('beforeunload', handler)
  }, [isDirty])

  const blocker = useBlocker(isDirty)

  const handleStay = useCallback(() => {
    if (blocker.state === 'blocked') blocker.reset()
  }, [blocker])

  const handleLeave = useCallback(() => {
    if (blocker.state === 'blocked') blocker.proceed()
  }, [blocker])

  function ConfirmDialog() {
    return (
      <Dialog
        open={blocker.state === 'blocked'}
        onClose={handleStay}
        maxWidth="xs"
        fullWidth
        data-testid="unsaved-changes-dialog"
      >
        <DialogTitle>Unsaved changes</DialogTitle>
        <DialogContent>
          <Typography variant="body2" color="textSecondary">
            You have unsaved changes in the {context}. If you leave now, your changes will be lost.
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={handleStay} variant="contained" autoFocus>
            Stay
          </Button>
          <Button onClick={handleLeave} color="warning">
            Leave anyway
          </Button>
        </DialogActions>
      </Dialog>
    )
  }

  return { ConfirmDialog }
}
