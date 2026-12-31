import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Container from '@mui/material/Container'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableContainer from '@mui/material/TableContainer'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import UtilityIcon from '@mui/icons-material/ElectricBoltOutlined'
import Chip from '@mui/material/Chip'
import Tooltip from '@mui/material/Tooltip'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { UtilityMeterResponse, CreateUtilityMeterRequest } from '../../contracts/generated/dashboards'
import { measurementKindLabel, meterTree, unitWarningFor } from './utilityMeterOptions'
import { UtilityMeterDialog } from './components/UtilityMeterDialog'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { OPEN_EDITOR_PARAM } from '../alerts/findingLinks'
import { PageHeader } from '../../components/PageHeader'

const SOURCE_UNAVAILABLE_HINT =
  'The device this meter reads from is offline or was removed by its plugin, so the meter gets no new readings. Point the meter at another device, or check the device page.'

export default function UtilityMetersPage() {
  const queryClient = useQueryClient()
  const [isDialogOpen, setIsDialogOpen] = useState(false)
  const [editingMeter, setEditingMeter] = useState<UtilityMeterResponse | null>(null)
  const [deleteConfirmMeter, setDeleteConfirmMeter] = useState<UtilityMeterResponse | null>(null)
  const [searchParams, setSearchParams] = useSearchParams()

  const {
    data: meters = [],
    isLoading,
    isError,
    error,
  } = useQuery({
    queryKey: queryKeys.utility.meters,
    queryFn: ({ signal }) => apiClient.utility.meters.list(signal),
  })

  const requestedMeter = meters.find((meter) => meter.id === searchParams.get(OPEN_EDITOR_PARAM))
  const dialogMeter = editingMeter ?? requestedMeter ?? null
  const [saveError, setSaveError] = useState<string | null>(null)
  const showSaveError = (failure: Error) => setSaveError(failure.message)

  const closeDialog = () => {
    setSaveError(null)
    setIsDialogOpen(false)
    setEditingMeter(null)
    if (searchParams.has(OPEN_EDITOR_PARAM)) setSearchParams({}, { replace: true })
  }

  const refreshMeterFigures = () => {
    void queryClient.invalidateQueries({ queryKey: queryKeys.utility.meters })
    void queryClient.invalidateQueries({ queryKey: queryKeys.utility.aggregation })
  }

  const createMutation = useMutation({
    mutationFn: (data: CreateUtilityMeterRequest) => apiClient.utility.meters.create(data),
    onSuccess: () => {
      refreshMeterFigures()
      closeDialog()
    },
    onError: showSaveError,
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, data }: { id: string; data: CreateUtilityMeterRequest }) =>
      apiClient.utility.meters.update(id, data),
    onSuccess: () => {
      refreshMeterFigures()
      closeDialog()
    },
    onError: showSaveError,
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => apiClient.utility.meters.delete(id),
    onSuccess: () => {
      refreshMeterFigures()
    },
  })

  const [dialogInstance, setDialogInstance] = useState(0)

  const handleAdd = () => {
    setSaveError(null)
    setEditingMeter(null)
    setDialogInstance((instance) => instance + 1)
    setIsDialogOpen(true)
  }

  const handleEdit = (meter: UtilityMeterResponse) => {
    setSaveError(null)
    setEditingMeter(meter)
    setDialogInstance((instance) => instance + 1)
    setIsDialogOpen(true)
  }

  const handleSave = (data: CreateUtilityMeterRequest) => {
    setSaveError(null)
    if (dialogMeter) {
      updateMutation.mutate({ id: dialogMeter.id, data })
    } else {
      createMutation.mutate(data)
    }
  }

  if (isLoading) return <Box sx={{ p: 4 }}>Loading...</Box>

  return (
    <Container maxWidth="lg" sx={{ py: 4 }}>
      <Box sx={{ mb: 3 }}>
        <PageHeader
          title="Utility meters"
          subtitle="Electricity, gas and water meters and where they read from."
          primaryAction={
            <Button variant="contained" startIcon={<AddIcon />} onClick={handleAdd}>
              Add meter
            </Button>
          }
        />
      </Box>

      {isError && (
        <Alert severity="error" sx={{ mb: 3 }}>
          Failed to load utility meters: {error instanceof Error ? error.message : 'Unknown error'}
        </Alert>
      )}

      <TableContainer component={Paper} elevation={0} sx={{ border: '1px solid', borderColor: 'divider' }}>
        <Table>
          <TableHead>
            <TableRow sx={{ bgcolor: 'action.hover' }}>
              <TableCell sx={{ fontWeight: 700 }}>Name</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Type</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Unit</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Kind</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Location</TableCell>
              <TableCell sx={{ fontWeight: 700 }}>Status</TableCell>
              <TableCell align="right" sx={{ fontWeight: 700 }}>Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {meterTree(meters).map(({ meter, depth, parentName }) => {
              const unitWarning = unitWarningFor(meter.unit, meter.measurementKind, meter.utilityType)
              return (
                <TableRow key={meter.id} hover data-testid="utility-meter-row">
                  <TableCell sx={{ pl: 2 + depth * 3 }}>
                    <Typography variant="body2" sx={{ fontWeight: 600 }}>
                      {depth > 0 && <Box component="span" aria-hidden sx={{ color: 'text.secondary', mr: 0.75 }}>↳</Box>}
                      {meter.name}
                    </Typography>
                    {parentName !== null && (
                      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                        {`Sub-meter of ${parentName}`}
                      </Typography>
                    )}
                    {meter.description && (
                      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
                        {meter.description}
                      </Typography>
                    )}
                  </TableCell>
                  <TableCell>
                    <Chip label={meter.utilityType} size="small" variant="outlined" />
                  </TableCell>
                  <TableCell>{meter.unit}</TableCell>
                  <TableCell>
                    <Typography variant="caption">{measurementKindLabel(meter.measurementKind)}</Typography>
                  </TableCell>
                  <TableCell>{meter.locationName ?? '-'}</TableCell>
                  <TableCell>
                    {meter.includeInCalculations ? (
                      <Chip label="Active" size="small" color="success" />
                    ) : (
                      <Chip label="Inactive" size="small" variant="outlined" />
                    )}
                    {meter.measuresWholeSupply && (
                      <Chip label="Whole supply" size="small" color="primary" variant="outlined" sx={{ ml: 1 }} />
                    )}
                    {!meter.sourceDeviceAvailable && (
                      <Tooltip title={SOURCE_UNAVAILABLE_HINT}>
                        <Chip
                          icon={<WarningAmberIcon fontSize="small" />}
                          label="Source unavailable"
                          size="small"
                          color="warning"
                          variant="outlined"
                          aria-label={SOURCE_UNAVAILABLE_HINT}
                          sx={{ ml: 1 }}
                        />
                      </Tooltip>
                    )}
                    {unitWarning && (
                      <Tooltip title={unitWarning}>
                        <Chip
                          icon={<WarningAmberIcon fontSize="small" />}
                          label="Unit"
                          size="small"
                          color="warning"
                          variant="outlined"
                          aria-label={unitWarning}
                          sx={{ ml: 1 }}
                        />
                      </Tooltip>
                    )}
                  </TableCell>
                  <TableCell align="right">
                    <IconButton
                      size="small"
                      aria-label="Edit meter"
                      onClick={() => handleEdit(meter)}
                    >
                      <EditIcon fontSize="small" />
                    </IconButton>
                    <IconButton
                      size="small"
                      color="error"
                      aria-label="Delete meter"
                      onClick={() => setDeleteConfirmMeter(meter)}
                    >
                      <DeleteIcon fontSize="small" />
                    </IconButton>
                  </TableCell>
                </TableRow>
              )
            })}
            {meters.length === 0 && (
              <TableRow>
                <TableCell colSpan={7} sx={{ py: 8, border: 0 }}>
                  <Stack spacing={1.5} sx={{ alignItems: 'center' }}>
                    <UtilityIcon sx={{ fontSize: 40, color: 'text.disabled' }} />
                    <Typography color="textSecondary">No utility meters configured yet.</Typography>
                    <Typography variant="body2" color="textSecondary">
                      Add an electricity, gas, or water meter to track consumption and cost.
                    </Typography>
                    <Button variant="contained" startIcon={<AddIcon />} onClick={handleAdd} sx={{ mt: 0.5 }}>
                      Add your first meter
                    </Button>
                  </Stack>
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </TableContainer>

      <UtilityMeterDialog
        key={`${dialogInstance}:${requestedMeter?.id ?? ''}`}
        open={isDialogOpen || requestedMeter !== undefined}
        onClose={closeDialog}
        onSave={handleSave}
        saveError={saveError}
        saving={createMutation.isPending || updateMutation.isPending}
        initialData={dialogMeter}
      />

      <ConfirmDialog
        open={!!deleteConfirmMeter}
        title="Delete meter"
        message={`Are you sure you want to delete "${deleteConfirmMeter?.name ?? ''}"?`}
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirmMeter) {
            deleteMutation.mutate(deleteConfirmMeter.id)
          }
          setDeleteConfirmMeter(null)
        }}
        onCancel={() => setDeleteConfirmMeter(null)}
      />

    </Container>
  )
}
