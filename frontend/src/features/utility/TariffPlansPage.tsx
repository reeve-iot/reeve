import { useState } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { useNavigate } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Container from '@mui/material/Container'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import ContentCopyIcon from '@mui/icons-material/ContentCopy'
import Chip from '@mui/material/Chip'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { CreateTariffPlanRequest } from '../../contracts/utilityContracts'
import { TariffPlanDialog } from './components/TariffPlanDialog'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { Timestamp } from '../../lib/Timestamp'
import { PageHeader } from '../../components/PageHeader'

export default function TariffPlansPage() {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const [isDialogOpen, setIsDialogOpen] = useState(false)
  const [deleteConfirmPlan, setDeleteConfirmPlan] = useState<{ id: string; name: string } | null>(null)

  const {
    data: plans = [],
    isLoading,
    isError,
    error,
  } = useQuery({
    queryKey: queryKeys.utility.tariffs,
    queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal),
  })

  const createMutation = useMutation({
    mutationFn: (data: CreateTariffPlanRequest) => apiClient.utility.tariffs.create(data),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariffs })
      setIsDialogOpen(false)
    },
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.utility.tariffs.delete(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariffs })
    },
  })

  const duplicateMutation = useMutation({
    mutationFn: (id: string) => apiClient.utility.tariffs.duplicate(id),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariffs })
    },
  })

  const [dialogInstance, setDialogInstance] = useState(0)

  const handleAdd = () => {
    setDialogInstance((instance) => instance + 1)
    setIsDialogOpen(true)
  }

  const handleSave = (data: CreateTariffPlanRequest) => {
    createMutation.mutate(data)
  }

  if (isLoading) return <Box sx={{ p: 4 }}>Loading...</Box>

  return (
    <Container maxWidth="lg" sx={{ py: 4 }}>
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="Tariff plans"
          subtitle="How your utility costs are calculated."
          primaryAction={
            <Button variant="contained" startIcon={<AddIcon />} onClick={handleAdd}>
              Create plan
            </Button>
          }
        />
      </Box>

      {isError && (
        <Alert severity="error" sx={{ mb: 3 }}>
          Failed to load tariff plans: {error instanceof Error ? error.message : 'Unknown error'}
        </Alert>
      )}

      <TableContainer component={Paper} elevation={0} sx={{ border: '1px solid', borderColor: 'divider' }}>
        <Table>
          <TableHead>
            <TableRow sx={{ bgcolor: 'action.hover' }}>
              <TableCell sx={{ fontWeight: 700 }}>Name</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Type</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Currency</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Mode</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Last updated</TableCell>
              <TableCell align="right" sx={{ fontWeight: 700 }}>Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {plans.map((plan) => (
              <TableRow
                key={plan.id}
                hover
                onClick={() => navigate(`/app/utility/tariffs/${plan.id}`)}
                sx={{ cursor: 'pointer' }}
              >
                <TableCell>
                  <Typography variant="body2" sx={{ fontWeight: 600 }}>
                    {plan.name}
                  </Typography>
                </TableCell>
                <TableCell>
                  <Chip label={plan.utilityType} size="small" variant="outlined" />
                </TableCell>
                <TableCell>{plan.currency}</TableCell>
                <TableCell>
                  <Chip
                    label={plan.mode === 'SimpleComponents' ? 'Simple' : 'Advanced'}
                    size="small"
                    color={plan.mode === 'SimpleComponents' ? 'primary' : 'secondary'}
                    variant="outlined"
                  />
                </TableCell>
                <TableCell>
                  <Timestamp value={plan.updatedAtUtc} fallback="-" />
                </TableCell>
                <TableCell align="right">
                  <IconButton
                    size="small"
                    aria-label="Duplicate plan"
                    onClick={(e) => {
                      e.stopPropagation()
                      duplicateMutation.mutate(plan.id)
                    }}
                  >
                    <ContentCopyIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    color="error"
                    aria-label="Delete plan"
                    onClick={(e) => {
                      e.stopPropagation()
                      setDeleteConfirmPlan({ id: plan.id, name: plan.name })
                    }}
                  >
                    <DeleteIcon fontSize="small" />
                  </IconButton>
                </TableCell>
              </TableRow>
            ))}
            {plans.length === 0 && (
              <TableRow>
                <TableCell colSpan={6} align="center" sx={{ py: 8 }}>
                  <Typography color="textSecondary">No tariff plans configured yet.</Typography>
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </TableContainer>

      <TariffPlanDialog
        key={dialogInstance}
        open={isDialogOpen}
        onClose={() => setIsDialogOpen(false)}
        onSave={handleSave}
      />

      <ConfirmDialog
        open={!!deleteConfirmPlan}
        title="Delete tariff plan"
        message={`Are you sure you want to delete tariff "${deleteConfirmPlan?.name ?? ''}"?`}
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirmPlan) {
            deleteMutation.mutate(deleteConfirmPlan.id)
          }
          setDeleteConfirmPlan(null)
        }}
        onCancel={() => setDeleteConfirmPlan(null)}
      />

    </Container>
  )
}
