import React from 'react'
import {
  Drawer,
  Box,
  Typography,
  IconButton,
  List,
  ListItem,
  ListItemText,
  Divider,
  Button,
  Chip,
  Tooltip,
  CircularProgress,
  Alert
} from '@mui/material'
import CloseIcon from '@mui/icons-material/Close'
import HistoryIcon from '@mui/icons-material/History'
import PublishIcon from '@mui/icons-material/Publish'
import RestoreIcon from '@mui/icons-material/Restore'
import CompareArrowsIcon from '@mui/icons-material/CompareArrows'
import { useQuery } from '@tanstack/react-query'
import { api } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import type { WorkflowVersionSummaryResponse } from '../../../../contracts/generated/automations'
import { Timestamp } from '../../../../lib/Timestamp'

interface WorkflowVersionHistoryDrawerProps {
  workflowId: string
  currentVersionNumber?: number | null
  isOpen: boolean
  onClose: () => void
  onDiff: (versionNumber: number) => void
  onRollback: (versionNumber: number) => void
  onPublish: () => void
  isPublishing: boolean
  hasUnpublishedChanges: boolean
}

export const WorkflowVersionHistoryDrawer: React.FC<WorkflowVersionHistoryDrawerProps> = ({
  workflowId,
  currentVersionNumber,
  isOpen,
  onClose,
  onDiff,
  onRollback,
  onPublish,
  isPublishing,
  hasUnpublishedChanges
}) => {
  const { data: versions, isLoading, error } = useQuery({
    queryKey: queryKeys.workflowVersions(workflowId),
    queryFn: () => api.workflows.getVersions(workflowId),
    enabled: isOpen
  })

  return (
    <Drawer
      anchor="right"
      open={isOpen}
      onClose={onClose}
      slotProps={{ paper: { sx: { width: 400 } } }}
    >
      <Box sx={{ p: 2, display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
          <HistoryIcon color="action" />
          <Typography variant="h6">Version history</Typography>
        </Box>
        <IconButton onClick={onClose} aria-label="Close version history">
          <CloseIcon />
        </IconButton>
      </Box>

      <Divider />

      <Box sx={{ p: 2, flex: 1, overflowY: 'auto' }}>
        {hasUnpublishedChanges && (
          <Alert
            severity="warning"
            sx={{ mb: 2 }}
            action={
              <Button
                color="inherit"
                size="small"
                startIcon={<PublishIcon />}
                onClick={onPublish}
                disabled={isPublishing}
              >
                Publish
              </Button>
            }
          >
            You have unpublished changes (Draft).
          </Alert>
        )}

        {isLoading ? (
          <Box sx={{ display: 'flex', justifyContent: 'center', p: 4 }}>
            <CircularProgress />
          </Box>
        ) : error ? (
          <Alert severity="error">Failed to load version history</Alert>
        ) : (
          <List disablePadding>
            {versions?.map((version: WorkflowVersionSummaryResponse) => (
              <React.Fragment key={version.id}>
                <ListItem
                  alignItems="flex-start"
                  sx={{
                    flexDirection: 'column',
                    py: 2,
                    bgcolor: version.versionNumber === currentVersionNumber ? 'action.selected' : 'transparent'
                  }}
                >
                  <Box sx={{ display: 'flex', width: '100%', justifyContent: 'space-between', mb: 1 }}>
                    <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                      <Typography variant="subtitle2" component="span">
                        Version {version.versionNumber}
                      </Typography>
                      {version.versionNumber === currentVersionNumber && (
                        <Chip label="Published" size="small" color="success" variant="outlined" />
                      )}
                      {!version.isPublished && (
                        <Chip label="Draft" size="small" color="warning" variant="outlined" />
                      )}
                    </Box>
                    <Typography variant="caption" color="textSecondary">
                      <Timestamp value={version.createdAtUtc} fallback="never" />
                    </Typography>
                  </Box>

                  <ListItemText
                    primary={version.changeMessage || 'No description'}
                    secondary={
                      <Tooltip title={`User ID: ${version.createdByUserId}`}>
                        <Typography variant="caption" color="textSecondary">
                          By User: {version.createdByUserId.substring(0, 8)}...
                        </Typography>
                      </Tooltip>
                    }
                    slotProps={{ primary: { variant: 'body2', sx: { mb: 1 } } }}
                  />

                  <Box sx={{ display: 'flex', gap: 1, mt: 1, width: '100%' }}>
                    <Tooltip title="Compare with current">
                      <IconButton
                        size="small"
                        onClick={() => onDiff(version.versionNumber)}
                        disabled={version.versionNumber === currentVersionNumber}
                      >
                        <CompareArrowsIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>

                    {version.versionNumber !== currentVersionNumber && version.isPublished && (
                      <Button
                        size="small"
                        variant="outlined"
                        startIcon={<RestoreIcon />}
                        onClick={() => onRollback(version.versionNumber)}
                      >
                        Restore
                      </Button>
                    )}
                  </Box>
                </ListItem>
                <Divider component="li" />
              </React.Fragment>
            ))}
          </List>
        )}
      </Box>
    </Drawer>
  )
}
