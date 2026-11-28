import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import Chip from '@mui/material/Chip'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControlLabel from '@mui/material/FormControlLabel'
import List from '@mui/material/List'
import ListItem from '@mui/material/ListItem'
import Stack from '@mui/material/Stack'
import type { PluginConfigFieldResponse, PluginUpdateAnomaly } from '../../contracts/generated/plugins'
import { ANOMALY_CODE_LABELS } from './pluginAnomalyLabels'
import { PluginAnomalyValueChange } from './PluginAnomalyValueChange'

interface PluginInstallAnomalyModalProps {
  open: boolean
  anomalies: PluginUpdateAnomaly[]
  onConfirm: (acknowledgedCodes: string[]) => void
  onClose: () => void
  busy?: boolean
  configFields?: readonly PluginConfigFieldResponse[]
}

export function PluginInstallAnomalyModal({
  open,
  anomalies,
  onConfirm,
  onClose,
  busy,
  configFields,
}: PluginInstallAnomalyModalProps) {
  const [acknowledged, setAcknowledged] = useState(false)

  const [prevOpen, setPrevOpen] = useState(open)
  if (open !== prevOpen) {
    setPrevOpen(open)
    setAcknowledged(false)
  }

  const hasCritical = anomalies.some((a) => a.severity === 'critical')
  const alertSeverity = hasCritical ? 'error' : 'warning'

  return (
    <Dialog
      open={open}
      onClose={busy ? undefined : onClose}
      maxWidth="sm"
      fullWidth
      aria-labelledby="install-anomaly-dialog-title"
    >
      <DialogTitle id="install-anomaly-dialog-title">
        Confirm plugin changes
      </DialogTitle>

      <DialogContent>
        <Stack spacing={2}>
          <Alert severity={alertSeverity} data-testid="anomaly-alert" data-severity={alertSeverity}>
            Anomalies were detected that require confirmation. Review the changes below before
            continuing with the installation.
          </Alert>

          <List dense disablePadding>
            {anomalies.map((a) => {
              const label = ANOMALY_CODE_LABELS[a.code] ?? a.code
              const isCritical = a.severity === 'critical'

              return (
                <ListItem
                  key={a.code}
                  data-testid={`anomaly-${a.code}`}
                  disableGutters
                  alignItems="flex-start"
                  sx={{ flexDirection: 'column', gap: 0.5 }}
                >
                  <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                    {isCritical ? (
                      <Chip
                        label={label}
                        size="small"
                        color="error"
                        variant="outlined"
                      />
                    ) : (
                      <Chip
                        label={label}
                        size="small"
                        color="warning"
                        variant="outlined"
                      />
                    )}
                  </Box>
                  <PluginAnomalyValueChange anomaly={a} configFields={configFields} />
                </ListItem>
              )
            })}
          </List>

          <FormControlLabel
            data-testid="anomaly-ack"
            control={
              <Checkbox
                checked={acknowledged}
                onChange={(event) => setAcknowledged(event.target.checked)}
                disabled={!!busy}
                slotProps={{ input: { 'aria-label': 'acknowledge-anomalies' } }}
              />
            }
            label="I understand these changes and confirm the installation"
          />
        </Stack>
      </DialogContent>

      <DialogActions>
        <Button onClick={onClose} disabled={!!busy}>
          Cancel
        </Button>
        <Button
          variant="contained"
          color={hasCritical ? 'error' : 'warning'}
          data-testid="anomaly-confirm"
          onClick={() => onConfirm(anomalies.map((a) => a.code))}
          disabled={!acknowledged || !!busy}
        >
          Confirm and install
        </Button>
      </DialogActions>
    </Dialog>
  )
}
