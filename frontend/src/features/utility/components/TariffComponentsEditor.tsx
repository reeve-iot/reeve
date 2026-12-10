import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import IconButton from '@mui/material/IconButton'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { TariffPlanResponse, TariffComponentResponse } from '../../../contracts/generated/dashboards'
import { TariffComponentDialog } from './TariffComponentDialog'
import { componentTypeLabel } from '../tariffVariableKinds'
import { ConfirmDialog } from '../../ui/ConfirmDialog'

interface TariffComponentsEditorProps {
  plan: TariffPlanResponse
}

export function TariffComponentsEditor({ plan }: TariffComponentsEditorProps) {
  const queryClient = useQueryClient()
  const [isDialogOpen, setIsDialogOpen] = useState(false)
  const [editingComponent, setEditingComponent] = useState<TariffComponentResponse | null>(null)
  const [deleteConfirm, setDeleteConfirm] = useState<TariffComponentResponse | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)

  const deleteMutation = useMutation({
    mutationFn: (componentId: string) => apiClient.utility.tariffs.deleteComponent(plan.id, componentId),
    onSuccess: () => {
      setActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariff(plan.id) })
    },
    onError: (e) => setActionError(`Could not delete the component: ${e instanceof Error ? e.message : String(e)}`),
  })

  const [dialogInstance, setDialogInstance] = useState(0)

  const handleAdd = () => {
    setEditingComponent(null)
    setDialogInstance((instance) => instance + 1)
    setIsDialogOpen(true)
  }

  const handleEdit = (c: TariffComponentResponse) => {
    setEditingComponent(c)
    setDialogInstance((instance) => instance + 1)
    setIsDialogOpen(true)
  }

  return (
    <Box>
      <Box sx={{ mb: 2, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          Cost components
        </Typography>
        <Button startIcon={<AddIcon />} size="small" onClick={handleAdd}>
          Add component
        </Button>
      </Box>

      {actionError && (
        <Alert severity="error" sx={{ mb: 2 }} onClose={() => setActionError(null)}>
          {actionError}
        </Alert>
      )}

      <Stack spacing={2}>
        {plan.components.map((c) => (
          <Card key={c.id} variant="outlined">
            <CardContent sx={{ py: 1.5, '&:last-child': { pb: 1.5 } }}>
              <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                <Box>
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
                    <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
                      {c.name}
                    </Typography>
                    <Chip label={componentTypeLabel(c.componentType)} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.65rem' }} />
                  </Box>
                  <Typography variant="body2" color="textSecondary">
                    {c.componentType.startsWith('Fixed')
                      ? `Fixed: ${c.fixedValue} ${plan.currency}`
                      : `${c.usageVariableName} * ${c.rateVariableName}`}
                  </Typography>
                </Box>
                <Box>
                  <IconButton size="small" aria-label={`Edit component ${c.name}`} onClick={() => handleEdit(c)}>
                    <EditIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    color="error"
                    aria-label={`Delete component ${c.name}`}
                    onClick={() => setDeleteConfirm(c)}
                  >
                    <DeleteIcon fontSize="small" />
                  </IconButton>
                </Box>
              </Box>
            </CardContent>
          </Card>
        ))}
        {plan.components.length === 0 && (
          <Typography color="textSecondary" align="center" sx={{ py: 4 }}>
            No cost components defined.
          </Typography>
        )}
      </Stack>

      <TariffComponentDialog
        key={dialogInstance}
        open={isDialogOpen}
        onClose={() => setIsDialogOpen(false)}
        plan={plan}
        initialData={editingComponent}
      />

      <ConfirmDialog
        open={!!deleteConfirm}
        title="Delete component"
        message={`Delete component "${deleteConfirm?.name ?? ''}"?`}
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirm) {
            deleteMutation.mutate(deleteConfirm.id)
          }
          setDeleteConfirm(null)
        }}
        onCancel={() => setDeleteConfirm(null)}
      />
    </Box>
  )
}
