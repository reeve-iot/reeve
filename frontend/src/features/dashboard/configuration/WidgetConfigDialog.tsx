import { useMemo, useState } from 'react'
import Dialog from '@mui/material/Dialog'
import DialogTitle from '@mui/material/DialogTitle'
import DialogContent from '@mui/material/DialogContent'
import DialogActions from '@mui/material/DialogActions'
import Button from '@mui/material/Button'
import TextField from '@mui/material/TextField'
import Box from '@mui/material/Box'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { definitionOf } from '../definitions/widgetDefinitions'
import type { Widget } from '../types'
import { CustomPreviewContext } from './customPreview'

interface WidgetConfigDialogProps {
  open: boolean
  widget: Widget | null
  onClose: () => void
  onSave: (updatedWidget: Widget) => void
  removedDeviceIds?: ReadonlySet<string>
}

function containsNaN(value: unknown): boolean {
  if (typeof value === 'number') return Number.isNaN(value)
  if (value && typeof value === 'object') return Object.values(value).some(containsNaN)
  return false
}

export function WidgetConfigDialog({ open, widget, onClose, onSave, removedDeviceIds }: WidgetConfigDialogProps) {
  const [draft, setDraft] = useState<Widget | null>(widget)
  const [prevWidget, setPrevWidget] = useState<Widget | null>(widget)
  const [isPreview, setIsPreview] = useState(false)
  const preview = useMemo(() => [isPreview, setIsPreview] as const, [isPreview])

  if (widget !== prevWidget) {
    setDraft(widget ? { ...widget } : null)
    setPrevWidget(widget)
  }

  const decimalGuard = useDecimalGuard()
  if (!draft) return null

  const hasInvalidNumber = decimalGuard.blocked || containsNaN(draft)

  const handleSave = () => {
    if (draft && !hasInvalidNumber) onSave(draft)
  }

  const definition = definitionOf(draft)

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Configure widget</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Box sx={{ pt: 1, display: 'flex', flexDirection: 'column', gap: 2 }}>
            <TextField
              label="Label override"
              value={draft.label || ''}
              onChange={(e) => setDraft({ ...draft, label: e.target.value || null })}
              fullWidth
              placeholder={draft.type.charAt(0).toUpperCase() + draft.type.slice(1)}
            />
            <CustomPreviewContext value={preview}>
              <definition.SettingsForm draft={draft} onChange={setDraft} removedDeviceIds={removedDeviceIds} />
            </CustomPreviewContext>
          </Box>
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onClose}>Cancel</Button>
        <Button onClick={handleSave} variant="contained" color="primary" disabled={hasInvalidNumber}>
          Save changes
        </Button>
      </DialogActions>
    </Dialog>
  )
}
