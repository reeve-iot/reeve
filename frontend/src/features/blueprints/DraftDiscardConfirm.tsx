import Alert from '@mui/material/Alert'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'

interface Props {
  action: 'update' | 'repair' | 'rollback'
  checked: boolean
  onChange: (checked: boolean) => void
}

export function DraftDiscardConfirm({ action, checked, onChange }: Props) {
  return (
    <Alert severity="warning">
      The installed workflow has unpublished draft changes. The {action} replaces the workflow with the blueprint and
      discards that draft; its published versions stay in the version history.
      <FormControlLabel
        sx={{ display: 'flex', mt: 1 }}
        control={<Checkbox checked={checked} onChange={(e) => onChange(e.target.checked)} />}
        label="Discard my draft changes"
      />
    </Alert>
  )
}
