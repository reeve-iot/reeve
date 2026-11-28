import { useState } from 'react'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Typography from '@mui/material/Typography'
import { WorkflowInputParametersForm } from '../../WorkflowInputParametersForm'
import { DecimalGuardContext, useDecimalGuard } from '../../../../lib/decimalGuard'

interface DebugStartDialogProps {
  open: boolean
  workflowId: string
  onStart: (inputParametersJson: string) => void
  onCancel: () => void
}

export function DebugStartDialog({ open, workflowId, onStart, onCancel }: DebugStartDialogProps) {
  const [inputsJson, setInputsJson] = useState('{}')
  const [isLoading, setIsLoading] = useState(true)
  const decimalGuard = useDecimalGuard()

  return (
    <Dialog open={open} onClose={onCancel} fullWidth maxWidth="sm" data-testid="debug-start-dialog">
      <DialogTitle>Start debugging</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
            The debugger runs the published version of the workflow. Fill in its input parameters, if it has any.
          </Typography>
          <WorkflowInputParametersForm workflowId={workflowId} inputParametersJson={inputsJson} onChange={setInputsJson} onLoadingChange={setIsLoading} />
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onCancel}>Cancel</Button>
        <Button variant="contained" disabled={isLoading || decimalGuard.blocked} onClick={() => onStart(inputsJson)} data-testid="debug-start-confirm">
          Start
        </Button>
      </DialogActions>
    </Dialog>
  )
}
