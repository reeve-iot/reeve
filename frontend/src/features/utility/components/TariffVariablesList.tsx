import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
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
import ScheduleIcon from '@mui/icons-material/Schedule'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type { TariffPlanResponse, TariffVariableResponse } from '../../../contracts/generated/dashboards'
import { TariffVariableDialog } from './TariffVariableDialog'
import { ScheduledRulesDialog } from './ScheduledRulesDialog'
import { ConfirmDialog } from '../../ui/ConfirmDialog'
import { pluralize } from '../../../lib/plural'
import { describeMeterMapping, variableKindLabel } from '../tariffVariableKinds'

interface TariffVariablesListProps {
  plan: TariffPlanResponse
}

export function TariffVariablesList({ plan }: TariffVariablesListProps) {
  const queryClient = useQueryClient()
  const [isVarDialogOpen, setIsVarDialogOpen] = useState(false)
  const [isRulesDialogOpen, setIsRulesDialogOpen] = useState(false)
  const [editingVar, setEditingVar] = useState<TariffVariableResponse | null>(null)
  const [selectedVarForRules, setSelectedVarForRules] = useState<TariffVariableResponse | null>(null)
  const [deleteConfirm, setDeleteConfirm] = useState<TariffVariableResponse | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)
  const hasMeasuredUsage = plan.variables.some((v) => v.kind === 'MeasuredUsage')
  const metersQuery = useQuery({
    queryKey: queryKeys.utility.meters,
    queryFn: ({ signal }) => apiClient.utility.meters.list(signal),
    enabled: hasMeasuredUsage,
  })

  const deleteMutation = useMutation({
    mutationFn: (variableId: string) => apiClient.utility.tariffs.deleteVariable(plan.id, variableId),
    onSuccess: () => {
      setActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariff(plan.id) })
    },
    onError: (e) => setActionError(e instanceof Error ? e.message : String(e)),
  })

  const [varDialogInstance, setVarDialogInstance] = useState(0)

  const handleAddVar = () => {
    setEditingVar(null)
    setVarDialogInstance((instance) => instance + 1)
    setIsVarDialogOpen(true)
  }

  const handleEditVar = (v: TariffVariableResponse) => {
    setEditingVar(v)
    setVarDialogInstance((instance) => instance + 1)
    setIsVarDialogOpen(true)
  }

  const handleManageRules = (v: TariffVariableResponse) => {
    setSelectedVarForRules(v)
    setIsRulesDialogOpen(true)
  }

  return (
    <Box>
      <Box sx={{ mb: 2, display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Typography variant="h6" sx={{ fontWeight: 600 }}>
          Variables
        </Typography>
        <Button startIcon={<AddIcon />} size="small" onClick={handleAddVar}>
          Add variable
        </Button>
      </Box>

      {actionError && (
        <Alert severity="error" sx={{ mb: 2 }} onClose={() => setActionError(null)}>
          {actionError}
        </Alert>
      )}

      <Stack spacing={2}>
        {plan.variables.map((v) => (
          <Card key={v.id} variant="outlined">
            <CardContent sx={{ py: 1.5, '&:last-child': { pb: 1.5 } }}>
              <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-start' }}>
                <Box>
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 0.5 }}>
                    <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>
                      {v.name}
                    </Typography>
                    <Chip label={variableKindLabel(v.kind)} size="small" variant="outlined" sx={{ height: 20, fontSize: '0.7rem' }} />
                    {v.unit && <Typography variant="caption" color="textSecondary">({v.unit})</Typography>}
                  </Box>
                  <Typography variant="body2" color="textSecondary">
                    {v.kind === 'Constant' && `Value: ${v.constantValue}`}
                    {v.kind === 'MeasuredUsage' &&
                      `Meter: ${describeMeterMapping(v.mappingConfigJson, metersQuery.data)}`}
                    {v.kind === 'ScheduledCoefficient' && (
                      <>
                        Default: {v.constantValue} · {pluralize(v.rules.length, 'rule')}
                      </>
                    )}
                  </Typography>
                </Box>
                <Box>
                  {v.kind === 'ScheduledCoefficient' && (
                    <IconButton size="small" title="Manage rules" onClick={() => handleManageRules(v)}>
                      <ScheduleIcon fontSize="small" />
                    </IconButton>
                  )}
                  <IconButton size="small" aria-label={`Edit variable ${v.name}`} onClick={() => handleEditVar(v)}>
                    <EditIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    color="error"
                    aria-label={`Delete variable ${v.name}`}
                    onClick={() => setDeleteConfirm(v)}
                  >
                    <DeleteIcon fontSize="small" />
                  </IconButton>
                </Box>
              </Box>
            </CardContent>
          </Card>
        ))}
        {plan.variables.length === 0 && (
          <Typography color="textSecondary" align="center" sx={{ py: 4 }}>
            No variables defined for this plan.
          </Typography>
        )}
      </Stack>

      <TariffVariableDialog
        key={varDialogInstance}
        open={isVarDialogOpen}
        onClose={() => setIsVarDialogOpen(false)}
        planId={plan.id}
        utilityType={plan.utilityType}
        initialData={editingVar}
      />

      {selectedVarForRules && (
        <ScheduledRulesDialog
          key={selectedVarForRules.id}
          open={isRulesDialogOpen}
          onClose={() => setIsRulesDialogOpen(false)}
          planId={plan.id}
          variable={selectedVarForRules}
        />
      )}

      <ConfirmDialog
        open={!!deleteConfirm}
        title="Delete variable"
        message={`Delete variable "${deleteConfirm?.name ?? ''}"?`}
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
