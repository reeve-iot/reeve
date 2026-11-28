import { useId, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import {
  Alert, Box, Button, ButtonBase, Checkbox, Collapse, FormControlLabel, FormGroup, FormHelperText, FormLabel, MenuItem, Paper,
  Skeleton, Stack, TextField, Typography,
} from '@mui/material'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import type { AlertDeliveryResponse, AlertDeliverySettings, AlertSeverity } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { deliveryFact } from './deliveryFact'
import { useAlertDelivery } from './useAlertDelivery'

const THRESHOLDS: readonly AlertSeverity[] = ['Warning', 'Error', 'Critical']

function sameSettings(a: AlertDeliverySettings, b: AlertDeliverySettings) {
  return a.minSeverity === b.minSeverity && a.sinkInstanceIds.length === b.sinkInstanceIds.length
    && a.sinkInstanceIds.every((id) => b.sinkInstanceIds.includes(id))
}

function Editor({ response }: { response: AlertDeliveryResponse }) {
  const queryClient = useQueryClient()
  const [draft, setDraft] = useState<AlertDeliverySettings | null>(null)
  const settings = draft ?? response.settings
  const liveSinks = response.availableSinks.filter((sink) => !sink.removed)
  const removedSinks = response.availableSinks.filter((sink) => sink.removed)
  const dirty = draft !== null && !sameSettings(draft, response.settings)
  const save = useMutation({
    mutationFn: (next: AlertDeliverySettings) => apiClient.alerts.putDelivery(next),
    onSuccess: (saved) => {
      queryClient.setQueryData(queryKeys.alertDelivery, saved)
      setDraft(null)
    },
    onError: () => undefined,
  })
  const edit = (changes: Partial<AlertDeliverySettings>) => {
    save.reset()
    setDraft({ ...settings, ...changes })
  }
  const toggle = (id: string, selected: boolean) => edit({
    sinkInstanceIds: selected ? [...settings.sinkInstanceIds, id] : settings.sinkInstanceIds.filter((item) => item !== id),
  })

  return (
    <Stack spacing={2} sx={{ pt: 1.5 }}>
      <TextField
        select
        size="small"
        label="Send alerts from"
        value={settings.minSeverity}
        onChange={(event) => edit({ minSeverity: event.target.value as AlertSeverity })}
        sx={{ maxWidth: 260 }}
        disabled={save.isPending}
      >
        {THRESHOLDS.map((severity) => <MenuItem key={severity} value={severity}>{severity}</MenuItem>)}
      </TextField>
      <Box component="fieldset" sx={{ border: 0, m: 0, p: 0, minWidth: 0 }} disabled={save.isPending}>
        <FormLabel component="legend" sx={{ mb: 0.5 }}>Send through</FormLabel>
        {liveSinks.length === 0 ? (
          <Typography variant="body2" color="textSecondary">No notification sink is running, so nothing can be sent.</Typography>
        ) : null}
        <FormGroup>
          {liveSinks.map((sink) => (
            <FormControlLabel
              key={sink.id}
              control={<Checkbox size="small" checked={settings.sinkInstanceIds.includes(sink.id)} onChange={(event) => toggle(sink.id, event.target.checked)} />}
              label={sink.running ? sink.displayName : `${sink.displayName} (not running)`}
              sx={{ '& .MuiFormControlLabel-label': { overflowWrap: 'anywhere' } }}
            />
          ))}
          {removedSinks.map((sink) => {
            const selected = settings.sinkInstanceIds.includes(sink.id)
            return (
              <FormControlLabel
                key={sink.id}
                control={<Checkbox size="small" checked={selected} disabled={!selected} onChange={(event) => toggle(sink.id, event.target.checked)} />}
                label={(
                  <>
                    Removed notification sink{' '}
                    <Typography component="span" variant="caption" color="textSecondary" data-testid="removed-sink-id">{sink.id}</Typography>
                  </>
                )}
                sx={{ '& .MuiFormControlLabel-label': { overflowWrap: 'anywhere' } }}
              />
            )
          })}
        </FormGroup>
        <FormHelperText>A new alert at or above the chosen severity is sent once, and again only if it gets worse.</FormHelperText>
      </Box>
      {save.isError ? (
        <Alert severity="error" data-testid="delivery-error">{save.error instanceof Error ? save.error.message : 'The settings could not be saved.'}</Alert>
      ) : null}
      <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center' }}>
        <Button variant="contained" size="small" disabled={!dirty || save.isPending} onClick={() => draft && save.mutate(draft)}>
          {save.isPending ? 'Saving…' : 'Save'}
        </Button>
        {save.isSuccess && !dirty ? <Typography role="status" variant="body2" color="textSecondary">Saved</Typography> : null}
      </Stack>
    </Stack>
  )
}

export function DeliverySettingsBox() {
  const { data, isLoading, error, refetch } = useAlertDelivery(true)
  const [open, setOpen] = useState(false)
  const bodyId = useId()

  let content
  if (error) {
    content = (
      <Alert severity="error">
        <Stack spacing={1} sx={{ alignItems: 'flex-start' }}>
          <span>The delivery settings could not be loaded: {error.message}</span>
          <Button color="inherit" size="small" variant="outlined" onClick={() => void refetch()}>Retry</Button>
        </Stack>
      </Alert>
    )
  } else if (isLoading || !data) {
    content = <Skeleton variant="text" height={32} data-testid="delivery-loading" />
  } else {
    content = (
      <>
        <ButtonBase
          onClick={() => setOpen(!open)}
          aria-expanded={open}
          aria-controls={bodyId}
          sx={{ width: '100%', display: 'flex', alignItems: 'flex-start', justifyContent: 'flex-start', textAlign: 'left', gap: 1.5 }}
        >
          <Box sx={{ display: 'flex', flexWrap: 'wrap', columnGap: 1.5, rowGap: 0.25, flex: 1, minWidth: 0, alignItems: 'baseline' }}>
            <Typography component="span" variant="body2" sx={{ fontWeight: 600, minWidth: { sm: 160 } }}>Delivery</Typography>
            <Typography component="span" variant="body2" color="textSecondary" sx={{ overflowWrap: 'anywhere', flex: '1 1 12rem' }} data-testid="delivery-fact">
              {deliveryFact(data)}
            </Typography>
          </Box>
          <ExpandMoreIcon fontSize="small" sx={{ color: 'text.secondary', transform: open ? 'rotate(180deg)' : 'none', transition: 'transform 150ms' }} />
        </ButtonBase>
        <Collapse in={open} unmountOnExit>
          <Box id={bodyId}><Editor response={data} /></Box>
        </Collapse>
      </>
    )
  }
  return <Paper variant="outlined" sx={{ px: { xs: 2, sm: 2.5 }, py: 1.25, bgcolor: 'background.paper' }} data-testid="delivery-box">{content}</Paper>
}
