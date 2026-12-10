import { useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import IconButton from '@mui/material/IconButton'
import Table from '@mui/material/Table'
import TableBody from '@mui/material/TableBody'
import TableCell from '@mui/material/TableCell'
import TableHead from '@mui/material/TableHead'
import TableRow from '@mui/material/TableRow'
import Typography from '@mui/material/Typography'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import EditIcon from '@mui/icons-material/Edit'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import type {
  TariffVariableResponse,
  ScheduledCoefficientRuleResponse,
  UpsertScheduledCoefficientRuleRequest,
} from '../../../contracts/generated/dashboards'
import { ScheduledRuleDialog } from './ScheduledRuleDialog'
import { ConfirmDialog } from '../../ui/ConfirmDialog'

interface ScheduledRulesDialogProps {
  open: boolean
  onClose: () => void
  planId: string
  variable: TariffVariableResponse
}

export function ScheduledRulesDialog({ open, onClose, planId, variable }: ScheduledRulesDialogProps) {
  const queryClient = useQueryClient()
  const [isRuleDialogOpen, setIsRuleDialogOpen] = useState(false)
  const [editingRule, setEditingRule] = useState<ScheduledCoefficientRuleResponse | null>(null)
  const [deleteConfirmRuleId, setDeleteConfirmRuleId] = useState<string | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)

  const deleteMutation = useMutation({
    mutationFn: (ruleId: string) => apiClient.utility.tariffs.deleteRule(planId, variable.id, ruleId),
    onSuccess: () => {
      setActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariff(planId) })
    },
    onError: (e) => setActionError(`Could not delete the rule: ${e instanceof Error ? e.message : String(e)}`),
  })

  const [ruleDialogInstance, setRuleDialogInstance] = useState(0)

  const handleAddRule = () => {
    setEditingRule(null)
    setRuleDialogInstance((instance) => instance + 1)
    setIsRuleDialogOpen(true)
  }

  const handleEditRule = (rule: ScheduledCoefficientRuleResponse) => {
    setEditingRule(rule)
    setRuleDialogInstance((instance) => instance + 1)
    setIsRuleDialogOpen(true)
  }

  const handleSaveRule = (data: UpsertScheduledCoefficientRuleRequest) => {
    setActionError(null)
    upsertRuleMutation.mutate(data)
  }

  const upsertRuleMutation = useMutation({
    mutationFn: (data: UpsertScheduledCoefficientRuleRequest) =>
      apiClient.utility.tariffs.upsertRule(planId, variable.id, editingRule?.id ?? null, data),
    onSuccess: () => {
      setActionError(null)
      void queryClient.invalidateQueries({ queryKey: queryKeys.utility.tariff(planId) })
      setIsRuleDialogOpen(false)
    },
    onError: (e) => setActionError(`Could not save the rule: ${e instanceof Error ? e.message : String(e)}`),
  })

  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        Rules for {variable.name}
        <Button startIcon={<AddIcon />} size="small" onClick={handleAddRule}>
          Add rule
        </Button>
      </DialogTitle>
      <DialogContent>
        {actionError && (
          <Alert severity="error" sx={{ mb: 2 }} onClose={() => setActionError(null)}>
            {actionError}
          </Alert>
        )}
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>Priority</TableCell>
              <TableCell>Days</TableCell>
              <TableCell>Time range</TableCell>
              <TableCell>Value</TableCell>
              <TableCell align="right">Actions</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {variable.rules.toSorted((a, b) => b.priority - a.priority).map((rule) => (
              <TableRow key={rule.id}>
                <TableCell>{rule.priority}</TableCell>
                <TableCell>{rule.daysOfWeek || 'Every day'}</TableCell>
                <TableCell>
                  {rule.startTime} - {rule.endTime}
                </TableCell>
                <TableCell sx={{ fontWeight: 700 }}>{rule.value}</TableCell>
                <TableCell align="right">
                  <IconButton
                    size="small"
                    aria-label={`Edit rule with priority ${rule.priority}`}
                    onClick={() => handleEditRule(rule)}
                  >
                    <EditIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    color="error"
                    aria-label={`Delete rule with priority ${rule.priority}`}
                    onClick={() => setDeleteConfirmRuleId(rule.id)}
                  >
                    <DeleteIcon fontSize="small" />
                  </IconButton>
                </TableCell>
              </TableRow>
            ))}
            {variable.rules.length === 0 && (
              <TableRow>
                <TableCell colSpan={5} align="center" sx={{ py: 4 }}>
                  <Typography color="textSecondary">No rules defined. Default value will be used.</Typography>
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Close</Button>
      </DialogActions>

      <ScheduledRuleDialog
        key={ruleDialogInstance}
        open={isRuleDialogOpen}
        onClose={() => setIsRuleDialogOpen(false)}
        onSave={handleSaveRule}
        initialData={editingRule}
      />

      <ConfirmDialog
        open={!!deleteConfirmRuleId}
        title="Delete rule"
        message="Delete this rule?"
        confirmLabel="Delete"
        onConfirm={() => {
          if (deleteConfirmRuleId) {
            deleteMutation.mutate(deleteConfirmRuleId)
          }
          setDeleteConfirmRuleId(null)
        }}
        onCancel={() => setDeleteConfirmRuleId(null)}
      />
    </Dialog>
  )
}
