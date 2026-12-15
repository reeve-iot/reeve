import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import Stack from '@mui/material/Stack'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import type { PluginConfigFieldResponse, RequestedPermission } from '../../contracts/generated/plugins'

export interface PluginAdditionalAsksDialogProps {
  open: boolean
  newPermissions: RequestedPermission[]
  newDeviceTypes: string[]
  newHosts: string[]
  onConfirm: (granted: { grantedCodes: string[]; grantedDeviceTypes: string[]; grantedHosts: string[] }) => void
  onClose: () => void
  busy?: boolean
  configFields?: readonly PluginConfigFieldResponse[]
}

function requiredCodesOf(permissions: RequestedPermission[]): string[] {
  return permissions.filter((p) => p.required).map((p) => p.code)
}

export function PluginAdditionalAsksDialog({
  open, newPermissions, newDeviceTypes, newHosts, onConfirm, onClose, busy, configFields,
}: PluginAdditionalAsksDialogProps) {
  const [codes, setCodes] = useState<string[]>(requiredCodesOf(newPermissions))
  const [types, setTypes] = useState<string[]>([])
  const [hosts, setHosts] = useState<string[]>([])
  const [prevOpen, setPrevOpen] = useState(open)
  if (open !== prevOpen) {
    setPrevOpen(open)
    if (open) {
      setCodes(requiredCodesOf(newPermissions))
      setTypes([])
      setHosts([])
    }
  }

  return (
    <Dialog open={open} onClose={busy ? undefined : onClose} fullWidth maxWidth="sm" aria-labelledby="additional-asks-title">
      <DialogTitle id="additional-asks-title">This update requests additional access</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <Alert severity="info">
            The new version requests permissions, device types, or network hosts you have not granted yet.
            Choose what to allow — the plugin updates regardless; ungranted asks simply stay denied.
          </Alert>
          <PluginPermissionConsent
            requestedPermissions={newPermissions}
            requestedDeviceTypes={newDeviceTypes}
            requestedHosts={newHosts}
            checkedCodes={codes}
            checkedDeviceTypes={types}
            checkedHosts={hosts}
            onChangeCodes={setCodes}
            onChangeDeviceTypes={setTypes}
            onChangeHosts={setHosts}
            disabled={busy}
            configFields={configFields}
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>Cancel</Button>
        <Button
          variant="contained"
          data-testid="additional-asks-confirm"
          disabled={busy}
          onClick={() => onConfirm({ grantedCodes: codes, grantedDeviceTypes: types, grantedHosts: hosts })}
        >
          Apply update
        </Button>
      </DialogActions>
    </Dialog>
  )
}
