import AddIcon from '@mui/icons-material/Add'
import RemoveIcon from '@mui/icons-material/Remove'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import IconButton from '@mui/material/IconButton'
import Typography from '@mui/material/Typography'
import type { HelperCounterWidget as HelperCounterWidgetType } from '../types'
import { useAct } from '../../widget-sdk/react/useAct'
import { useWatch } from '../../widget-sdk/react/useWatch'

interface Props {
  widget: HelperCounterWidgetType
}

export function HelperCounterWidget({ widget }: Props) {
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

  const value = Number(helper.valueJson) || 0
  const step = helper.settings.defaultIncrement ?? 1
  const increment = (delta: number) => act({ kind: 'incrementHelper', helperId: widget.helperId, delta })

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', alignItems: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">{helper.displayName}</Typography>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
        <IconButton
          color="primary"
          onClick={() => increment(-step)}
          disabled={isPending || !helper.canChange}
          aria-label={`Decrement ${helper.name}`}
          data-testid={`helper-counter-dec-${helper.name}`}
        >
          <RemoveIcon />
        </IconButton>
        <Typography variant="h4" sx={{ fontWeight: 700, minWidth: 60, textAlign: 'center' }} data-testid={`helper-counter-value-${helper.name}`}>
          {value}
        </Typography>
        <IconButton
          color="primary"
          onClick={() => increment(step)}
          disabled={isPending || !helper.canChange}
          aria-label={`Increment ${helper.name}`}
          data-testid={`helper-counter-inc-${helper.name}`}
        >
          <AddIcon />
        </IconButton>
      </Box>
      {error ? <Alert severity="error">{error.message}</Alert> : null}
    </Box>
  )
}
