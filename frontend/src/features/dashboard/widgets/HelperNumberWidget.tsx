import { useState } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { HelperNumberWidget as HelperNumberWidgetType } from '../types'
import { DecimalField } from '../../../components/DecimalField'
import { canonicalDecimalText } from '../../../lib/decimal'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { useAct } from '../../widget-sdk/react/useAct'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface Props {
  widget: HelperNumberWidgetType
}

export function HelperNumberWidget({ widget }: Props) {
  const watched = useWatch(widget.helperId ? { kind: 'helper', id: widget.helperId } : null)
  const { act, isPending, error } = useAct({ onError: 'inline' })

  const canonicalValue = watched.status === 'ready' ? watched.value.valueJson : ''
  const [draftState, setDraftState] = useState<{ value: number | null; synced: string }>({ value: null, synced: '' })
  if (draftState.synced !== canonicalValue) {
    setDraftState({ value: canonicalValue.trim() === '' ? null : Number(canonicalValue), synced: canonicalValue })
  }
  const draft = draftState.value
  const inputGuard = useDecimalGuard()
  const setDraft = (value: number | null) => setDraftState((prev) => ({ ...prev, value }))

  if (!widget.helperId) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="warning">Helper not configured</Alert>
      </Box>
    )
  }

  if (watched.status === 'loading') {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 80 }}>
        <CircularProgress size={20} />
      </Box>
    )
  }

  if (watched.status === 'missing') return null

  if (watched.status === 'failed') {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="error">Helper could not be loaded</Alert>
      </Box>
    )
  }

  const helper = watched.value

  const config = helper.settings
  const numericValue = Number(helper.valueJson)
  const hasMinMax = typeof config.min === 'number' && typeof config.max === 'number'

  const submit = (value: number | null) => {
    if (value === null || !Number.isFinite(value) || inputGuard.blocked) return
    const canonical = canonicalDecimalText(value)
    if (canonical === helper.valueJson) return
    act({ kind: 'setHelper', helperId: widget.helperId, valueJson: canonical })
  }

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">{helper.displayName}</Typography>
      <Typography variant="h6" sx={{ fontWeight: 700 }}>
        {Number.isFinite(numericValue) ? numericValue : '—'}
        {config.unit ? <Typography variant="body2" component="span" sx={{ ml: 0.5 }} color="textSecondary">{config.unit}</Typography> : null}
      </Typography>

      {hasMinMax ? (
        <Stack spacing={1} sx={{ mt: 1 }}>
          <Slider
            value={Number.isFinite(numericValue) ? numericValue : (config.min ?? 0)}
            min={config.min ?? 0}
            max={config.max ?? 100}
            step={config.step ?? undefined}
            disabled={isPending || !helper.canChange}
            onChange={(_event, value) => {
              if (typeof value === 'number') setDraft(value)
            }}
            onChangeCommitted={(_event, value) => {
              if (typeof value === 'number') submit(value)
            }}
            valueLabelDisplay="auto"
            data-testid={`helper-number-slider-${helper.name}`}
          />
        </Stack>
      ) : (
        <DecimalGuardContext value={inputGuard.registry}>
          <DecimalField
            size="small"
            value={draft}
            onChange={setDraft}
            min={config.min}
            max={config.max}
            onBlur={() => submit(draft)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                submit(draft)
                ;(event.target as HTMLInputElement).blur()
              }
            }}
            disabled={isPending || !helper.canChange}
            data-testid={`helper-number-input-${helper.name}`}
            sx={{ mt: 1 }}
          />
        </DecimalGuardContext>
      )}

      {error ? <Alert severity="error">{error.message}</Alert> : null}
    </Box>
  )
}
