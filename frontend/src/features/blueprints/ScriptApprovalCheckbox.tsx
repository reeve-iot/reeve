import Alert from '@mui/material/Alert'
import Checkbox from '@mui/material/Checkbox'
import Divider from '@mui/material/Divider'
import FormControlLabel from '@mui/material/FormControlLabel'

interface Props {
  checked: boolean
  onChange: (checked: boolean) => void
}

export function ScriptApprovalCheckbox({ checked, onChange }: Props) {
  return (
    <>
      <Divider />
      <FormControlLabel
        control={<Checkbox checked={checked} onChange={(e) => onChange(e.target.checked)} />}
        label="I understand this blueprint contains custom scripts and I approve their execution"
      />
    </>
  )
}

export function ScriptApprovalAskedNotice({ nodeIds }: { nodeIds: string[] }) {
  return (
    <Alert severity="warning">
      With these inputs the blueprint runs custom script nodes
      {nodeIds.length > 0 ? ` (${nodeIds.join(', ')})` : ''}. Approve them below and try again.
    </Alert>
  )
}
