import { Alert, Box, Button, Chip, Paper, Skeleton, Stack, Typography } from '@mui/material'
import CheckCircleOutlineIcon from '@mui/icons-material/CheckCircleOutlined'
import ErrorOutlineIcon from '@mui/icons-material/ErrorOutlined'
import WarningAmberIcon from '@mui/icons-material/WarningAmber'
import type { SystemStatusResponse } from '../../contracts/systemStatusContracts'
import { SEVERITY_TONE } from '../alerts/severity'
import { boxOrder, boxTitleOrId } from './boxCatalog'
import { parseStatusLine } from './statusLine'

interface StatusLineProps {
  status: SystemStatusResponse | undefined
  isLoading: boolean
  error: Error | null
  onRetry: () => void
}

type ParsedStatusLine = ReturnType<typeof parseStatusLine>
type Tone = 'clear' | (typeof SEVERITY_TONE)[keyof typeof SEVERITY_TONE] | 'warning'

function toneOf(line: ParsedStatusLine): Tone {
  if (line.clear) return 'clear'
  return line.worst ? SEVERITY_TONE[line.worst] : 'warning'
}

function renderToneIcon(tone: Tone) {
  const sx = { color: tone === 'clear' ? 'text.secondary' : `${tone}.main`, flexShrink: 0 }
  if (tone === 'clear') return <CheckCircleOutlineIcon sx={sx} />
  return tone === 'error' ? <ErrorOutlineIcon sx={sx} /> : <WarningAmberIcon sx={sx} />
}

export function StatusLine({ status, isLoading, error, onRetry }: StatusLineProps) {
  if (error) {
    return (
      <Alert severity="error" action={<Button color="inherit" size="small" onClick={onRetry}>Retry</Button>}>
        System status could not be loaded: {error.message}
      </Alert>
    )
  }
  if (isLoading || !status) {
    return (
      <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="status-line-loading">
        <Skeleton variant="text" width="45%" sx={{ fontSize: '1.5rem' }} />
        <Skeleton variant="text" width="25%" />
      </Paper>
    )
  }

  const line = parseStatusLine(status.statusLine)
  const tone = toneOf(line)
  const where = status.boxes.filter((box) => box.state === 'Attention').sort((a, b) => boxOrder(a.id) - boxOrder(b.id))
    .map((box) => boxTitleOrId(box.id))
  const accent = tone === 'clear' ? 'divider' : `${tone}.main`
  return (
    <Paper
      variant="outlined"
      role="status"
      data-testid="system-status-line"
      data-tone={tone}
      sx={{
        p: 2.5,
        bgcolor: tone === 'clear' ? 'background.paper' : `${tone}.50`,
        borderLeft: 6,
        borderLeftColor: accent,
      }}
    >
      <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
        {renderToneIcon(tone)}
        <Box sx={{ minWidth: 0 }}>
          <Typography variant="h5" component="p" sx={{ color: tone === 'clear' ? 'text.secondary' : `${tone}.main`, fontWeight: 700 }}>
            {line.headline}
          </Typography>
          {line.split ? <Typography variant="body2" color="textSecondary">{line.split}</Typography> : null}
          {!line.clear && where.length > 0 ? (
            <Typography variant="body2" color="textSecondary" data-testid="status-line-boxes">Needs attention in {where.join(', ')}</Typography>
          ) : null}
        </Box>
      </Stack>
      {line.incomplete ? (
        <Chip size="small" color="warning" variant="outlined" label={line.incomplete} sx={{ mt: 1.5, maxWidth: '100%' }} />
      ) : null}
    </Paper>
  )
}
