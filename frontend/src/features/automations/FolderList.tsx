import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import {
  Box,
  Typography,
  Button,
  Stack,
  IconButton,
  Dialog,
  TextField,
  DialogTitle,
  DialogContent,
  DialogActions,
  Chip,
  Skeleton,
  Alert,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import EditIcon from '@mui/icons-material/Edit'
import DeleteIcon from '@mui/icons-material/Delete'
import FolderIcon from '@mui/icons-material/Folder'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import type { AutomationFolderResponse, CreateAutomationFolderRequest } from '../../contracts/generated/automations'

interface FolderListProps {
  selectedFolderId?: string | null;
  onFilterChange?: (folderId: string | null) => void;
}

export function FolderList({ selectedFolderId, onFilterChange }: FolderListProps) {
  const [isDialogOpen, setIsDialogOpen] = useState(false)
  const [deleteConfirmId, setDeleteConfirmId] = useState<string | null>(null)
  const [editingFolder, setEditingFolder] = useState<AutomationFolderResponse | null>(null)
  const [name, setName] = useState('')
  const [color, setColor] = useState('#2196F3')

  const foldersQuery = useQuery({
    queryKey: queryKeys.automationFolders,
    queryFn: ({ signal }) => apiClient.automationFolders.list(signal),
  })

  const createMutation = useMutation({
    mutationFn: (payload: CreateAutomationFolderRequest) => apiClient.automationFolders.create(payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automationFolders })
      handleClose()
    }
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, payload }: { id: string, payload: CreateAutomationFolderRequest }) =>
      apiClient.automationFolders.update(id, payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automationFolders })
      handleClose()
    }
  })

  const deleteMutation = useMutation({
    mutationFn: apiClient.automationFolders.delete,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.automationFolders })
      void queryClient.invalidateQueries({ queryKey: queryKeys.automations })
      void queryClient.invalidateQueries({ queryKey: queryKeys.workflows })
      setDeleteConfirmId(null)
    }
  })

  const closeDeleteConfirm = () => {
    setDeleteConfirmId(null)
    deleteMutation.reset()
  }

  const handleOpen = (folder?: AutomationFolderResponse) => {
    if (folder) {
      setEditingFolder(folder)
      setName(folder.name)
      setColor(folder.color || '#2196F3')
    } else {
      setEditingFolder(null)
      setName('')
      setColor('#2196F3')
    }
    setIsDialogOpen(true)
  }

  const handleClose = () => {
    setIsDialogOpen(false)
    setEditingFolder(null)
    setName('')
    setColor('#2196F3')
  }

  const handleSubmit = () => {
    const payload = { name, color, icon: 'folder' }
    if (editingFolder) {
      updateMutation.mutate({ id: editingFolder.id, payload })
    } else {
      createMutation.mutate(payload)
    }
  }

  return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 2 }}>
        <Typography variant="h6" sx={{ fontWeight: 700 }}>Folders</Typography>
        <Button 
          size="small"
          startIcon={<AddIcon />}
          onClick={() => handleOpen()}
        >
          New folder
        </Button>
      </Box>

      {foldersQuery.isLoading ? (
        <Skeleton variant="rectangular" height={36} width={80} sx={{ borderRadius: 2, mb: 1 }} />
      ) : (
        <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', gap: 1 }}>
          <Chip 
            label="All" 
            variant={selectedFolderId === null || selectedFolderId === undefined ? "filled" : "outlined"}
            color="primary"
            onClick={() => onFilterChange?.(null)}
          />
          {foldersQuery.data?.map((folder) => (
            <Box key={folder.id} sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
              <Chip
                label={folder.name}
                variant={selectedFolderId === folder.id ? "filled" : "outlined"}
                onClick={() => onFilterChange ? onFilterChange(folder.id) : handleOpen(folder)}
                onDelete={() => handleOpen(folder)}
                deleteIcon={<EditIcon sx={{ fontSize: '16px !important' }} />}
                // eslint-disable-next-line no-restricted-syntax -- a user-picked folder colour is the fill, and white is the ink that reads on most of them
                avatar={<FolderIcon style={{ color: selectedFolderId === folder.id ? '#fff' : (folder.color || undefined) }} />}
                sx={{ 
                  borderColor: folder.color || undefined,
                  bgcolor: selectedFolderId === folder.id ? folder.color : undefined,
                  '& .MuiChip-label': {
                    fontWeight: selectedFolderId === folder.id ? 700 : 400
                  }
                }}
              />
              <IconButton 
                size="small" 
                onClick={() => setDeleteConfirmId(folder.id)}
                sx={{ p: 0.5 }}
              >
                <DeleteIcon sx={{ fontSize: 18 }} color="error" />
              </IconButton>
            </Box>
          ))}
        </Stack>
      )}

      <Dialog open={!!deleteConfirmId} onClose={closeDeleteConfirm}>
        <DialogTitle>Delete folder?</DialogTitle>
        <DialogContent>
          <Typography variant="body2">
            Are you sure you want to delete this folder? Workflows and automations in this folder will become ungrouped.
          </Typography>
          {deleteMutation.isError && (
            <Alert severity="error" role="alert" sx={{ mt: 1.5 }}>
              {deleteMutation.error.message}
            </Alert>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={closeDeleteConfirm}>Cancel</Button>
          <Button 
            color="error" 
            variant="contained"
            onClick={() => deleteConfirmId && deleteMutation.mutate(deleteConfirmId)}
            disabled={deleteMutation.isPending}
          >
            Delete
          </Button>
        </DialogActions>
      </Dialog>

      <Dialog open={isDialogOpen} onClose={handleClose}>
        <DialogTitle>{editingFolder ? 'Edit folder' : 'Create new folder'}</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            <TextField
              label="Folder name"
              fullWidth
              value={name}
              onChange={(e) => setName(e.target.value)}
            />
            <TextField
              label="Color"
              type="color"
              fullWidth
              value={color}
              onChange={(e) => setColor(e.target.value)}
              helperText="Pick a color for your folder"
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={handleClose}>Cancel</Button>
          <Button 
            onClick={handleSubmit}
            disabled={!name || createMutation.isPending || updateMutation.isPending}
            variant="contained"
          >
            {editingFolder ? 'Save changes' : 'Create'}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}
