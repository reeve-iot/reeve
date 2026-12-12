import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import ListItemIcon from '@mui/material/ListItemIcon'
import MenuItem from '@mui/material/MenuItem'
import Chip from '@mui/material/Chip'
import LinearProgress from '@mui/material/LinearProgress'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import AutorenewIcon from '@mui/icons-material/Autorenew'
import CloseIcon from '@mui/icons-material/Close'
import type { DeviceModelEvent } from '../../../contracts/deviceModelEventContracts'
import { FindingList } from '../../alerts/FindingList'
import type { Rediscovery } from './useRediscovery'
import { describeDelta, describeFailureReason, describeRenumber } from './modelDiff'

const CLASSIFICATION_LABELS: Record<string, string> = {
  None: 'No change',
  Additive: 'Additive',
  Breaking: 'Breaking',
  Mixed: 'Breaking and additive',
}

function ModelDiff({ event }: { event: DeviceModelEvent }) {
  const breaking = event.deltas.filter((delta) => delta.category === 'Breaking')
  const additive = event.deltas.filter((delta) => delta.category !== 'Breaking')
  const groups = [
    { title: 'Breaking changes', color: 'error' as const, items: breaking.map(describeDelta) },
    { title: 'Additive changes', color: 'success' as const, items: additive.map(describeDelta) },
    { title: 'Renumbered channels', color: 'warning' as const, items: event.renumberMap.map(describeRenumber) },
  ].filter((group) => group.items.length > 0)
  return (
    <Stack spacing={1.5} component="section" aria-label="Model changes">
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap', gap: 1 }}>
        <Typography variant="subtitle2" component="h4" sx={{ fontWeight: 600 }}>
          What changed
        </Typography>
        <Chip
          size="small"
          label={CLASSIFICATION_LABELS[event.classification] ?? event.classification}
          color={event.classification === 'Breaking' || event.classification === 'Mixed' ? 'warning' : 'default'}
        />
      </Stack>
      {groups.length === 0 ? (
        <Typography variant="body2" color="textSecondary">The model event lists no individual changes.</Typography>
      ) : groups.map((group) => (
        <Box key={group.title}>
          <Typography variant="caption" component="p" sx={{ fontWeight: 700, color: `${group.color}.main` }}>
            {group.title}
          </Typography>
          <Box component="ul" sx={{ m: 0, mt: 0.5, pl: 2.5, overflowWrap: 'anywhere' }}>
            {group.items.map((text, index) => (
              <Typography key={`${text}-${index}`} component="li" variant="body2">{text}</Typography>
            ))}
          </Box>
        </Box>
      ))}
    </Stack>
  )
}

export function RediscoverMenuItem({ rediscovery, logicalDeviceDisplayName, onSelect }: {
  rediscovery: Rediscovery
  logicalDeviceDisplayName: string
  onSelect?: () => void
}) {
  const { running, jobId, run } = rediscovery
  return (
    <MenuItem
      disabled={running}
      title={`Ask the plugin to describe this device again. A new model is applied at once, and everything that uses ${logicalDeviceDisplayName} is re-checked.`}
      onClick={() => {
        onSelect?.()
        run()
      }}
    >
      <ListItemIcon><AutorenewIcon fontSize="small" /></ListItemIcon>
      {jobId !== null && !running ? 'Rediscover again' : 'Rediscover'}
    </MenuItem>
  )
}

function renderRediscoveryProgress({ running, contactLost, progress }: Rediscovery) {
  if (!running) return null
  return (
    <Box role="status" aria-live="polite">
      <Typography variant="body2" sx={{ mb: 1 }}>
        {contactLost ? 'Lost contact with the server, still checking…' : `Step ${progress.step} of 2 · ${progress.label}`}
      </Typography>
      <LinearProgress
        variant="determinate"
        value={progress.value}
        aria-label="Re-discovery progress"
        sx={{ borderRadius: 1, height: 6 }}
      />
    </Box>
  )
}

function renderRediscoveryAlerts({ job, phase, actionError }: Rediscovery) {
  return (
    <>
      {actionError ? (
        <Alert severity="error" role="alert">
          {actionError.message}
        </Alert>
      ) : null}

      {phase === 'failed' && job ? (
        <Alert severity="error" role="alert">
          {describeFailureReason(job.reason)}
        </Alert>
      ) : null}

      {phase === 'unknown' && job ? (
        <Alert severity="warning" role="status">
          {`The job ended in a state this version does not recognise (${job.state}).`}
        </Alert>
      ) : null}

      {phase === 'unchanged' ? (
        <Alert severity="info" role="status">
          The plugin reported the same model as before. Nothing changed.
        </Alert>
      ) : null}
    </>
  )
}

function renderAppliedChanges({ event, eventsQuery }: Rediscovery) {
  if (event) return <ModelDiff event={event} />
  if (eventsQuery.isError) return <Alert severity="warning">The list of changes could not be loaded.</Alert>
  if (eventsQuery.isPending || eventsQuery.isFetching) return <Typography role="status" variant="body2">Loading the list of changes…</Typography>
  return <Typography variant="body2" color="textSecondary">The change record is no longer available.</Typography>
}

function renderRediscoveryApplied(rediscovery: Rediscovery) {
  const { job, phase } = rediscovery
  if (phase !== 'applied') return null
  return (
    <Stack spacing={1.5}>
      <Alert severity={job?.revalidation === 'pending' ? 'info' : 'success'} role="status">
        {job?.revalidation === 'pending'
          ? 'The new model is applied. Dependent automations, scenes and workflows are still being checked, and the findings below update when that finishes.'
          : 'The new model is applied and everything that uses this device has been checked.'}
      </Alert>
      {renderAppliedChanges(rediscovery)}
    </Stack>
  )
}

function renderRediscoveryFindings({ showFindings, logicalDeviceId }: Rediscovery) {
  if (!showFindings) return null
  return (
    <Stack spacing={1}>
      <Typography variant="subtitle2" component="h4" sx={{ fontWeight: 600 }}>Findings</Typography>
      <Box
        sx={{
          '& h5': { m: 0, mt: 1, fontSize: '0.75rem', fontWeight: 700, color: 'text.secondary' },
          '& ul': { m: 0, mt: 0.5, pl: 2.5, overflowWrap: 'anywhere' },
          '& li, & p': { fontSize: '0.875rem', lineHeight: 1.43 },
        }}
      >
        <FindingList source={{ deviceId: logicalDeviceId }} headingLevel={5} />
      </Box>
    </Stack>
  )
}

export function RediscoveryResult({ rediscovery }: { rediscovery: Rediscovery }) {
  const { running, hasResult, close } = rediscovery
  if (!hasResult) return null

  return (
    <Paper elevation={1} sx={{ p: 3 }} component="section" aria-label="Rediscover result">
      <Stack spacing={2}>
        <Stack direction="row" spacing={2} sx={{ justifyContent: 'space-between', alignItems: 'flex-start' }}>
          <Typography variant="h6" component="h3" color="textPrimary" sx={{ fontWeight: 600 }}>
            Rediscover
          </Typography>
          {running ? null : (
            <IconButton size="small" aria-label="Close result" onClick={close}>
              <CloseIcon fontSize="small" />
            </IconButton>
          )}
        </Stack>

        {renderRediscoveryProgress(rediscovery)}

        {renderRediscoveryAlerts(rediscovery)}

        {renderRediscoveryApplied(rediscovery)}

        {renderRediscoveryFindings(rediscovery)}
      </Stack>
    </Paper>
  )
}
