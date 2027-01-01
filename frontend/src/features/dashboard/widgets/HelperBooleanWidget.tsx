import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import type { HelperBooleanWidget as HelperBooleanWidgetType } from '../types'
import { useAct } from '../../widget-sdk/react/useAct'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface Props {
  widget: HelperBooleanWidgetType
}

export function HelperBooleanWidget({ widget }: Props) {
  const watched = useWatch(widget.helperId ? { kind: 'helper', id: widget.helperId } : null)
  const { act, isPending, error } = useAct({ onError: 'inline' })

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

  const isOn = helper.valueJson.trim() === 'true'

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">
        {helper.name}
      </Typography>
      <FormControlLabel
        control={(
          <Switch
            checked={isOn}
            onChange={(event) =>
              act({ kind: 'setHelper', helperId: widget.helperId, valueJson: event.target.checked ? 'true' : 'false' })
            }
            disabled={isPending || !helper.canChange}
            data-testid={`helper-bool-switch-${helper.name}`}
          />
        )}
        label={helper.displayName}
      />
      {error ? <Alert severity="error">{error.message}</Alert> : null}
    </Box>
  )
}
