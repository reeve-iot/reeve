import { useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Alert, Box, Button, Chip, MenuItem, Paper, Skeleton, Stack, TextField, Typography } from '@mui/material'
import CheckCircleOutlineIcon from '@mui/icons-material/CheckCircleOutlined'
import { alertBoxSchema, type AlertBox, type AlertListFilter } from '../../contracts/alertContracts'
import { AlertList } from '../alerts/AlertList'
import { useAuthStore } from '../auth/authStore'
import { useAlerts } from '../alerts/useAlerts'
import { AREA_LABELS } from './boxCatalog'
import { DeliverySettingsBox } from './DeliverySettingsBox'

type FilterId = 'attention' | 'acknowledged' | 'snoozed' | 'silenced' | 'resolved' | 'information'

interface FilterDefinition {
  id: FilterId
  label: string
  query: AlertListFilter
  empty: string
}

const FILTERS: readonly FilterDefinition[] = [
  { id: 'attention', label: 'Needs attention', query: { state: 'Open', needsAttention: true }, empty: 'Nothing needs attention' },
  { id: 'acknowledged', label: 'Acknowledged', query: { state: 'Open', needsAttention: false, suppressed: false, minSeverity: 'Warning' }, empty: 'No acknowledged alerts' },
  { id: 'snoozed', label: 'Snoozed', query: { state: 'Open', suppression: 'Snoozed' }, empty: 'No snoozed alerts' },
  { id: 'silenced', label: 'Silenced', query: { state: 'Open', suppression: 'Silenced' }, empty: 'No silenced alerts' },
  { id: 'resolved', label: 'Resolved', query: { state: 'Resolved' }, empty: 'No resolved alerts' },
  { id: 'information', label: 'Information', query: { state: 'Open', needsAttention: false, suppressed: false, maxSeverity: 'Info' }, empty: 'No information entries' },
]

const PAGE_SIZE = 100
const MAX_LIMIT = 500

function readFilter(value: string | null): FilterDefinition {
  return FILTERS.find((filter) => filter.id === value) ?? FILTERS[0]
}

function readArea(value: string | null): AlertBox | null {
  const parsed = alertBoxSchema.safeParse(value)
  return parsed.success ? parsed.data : null
}

function ListSkeleton() {
  return (
    <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="alerts-loading">
      {[0, 1, 2].map((row) => <Skeleton key={row} variant="text" height={36} />)}
    </Paper>
  )
}

export function AlertsTab() {
  const [params, setParams] = useSearchParams()
  const filter = readFilter(params.get('filter'))
  const area = readArea(params.get('box'))
  const [limit, setLimit] = useState(PAGE_SIZE)
  const canManageDelivery = useAuthStore((state) => state.user?.permissions.includes('home.manage') ?? false)
  const { data, isLoading, error, refetch } = useAlerts({ ...filter.query, ...(area ? { box: area } : {}), limit }, { keepPrevious: true })

  const update = (changes: Record<string, string | null>) => {
    const next = new URLSearchParams(params)
    for (const [key, value] of Object.entries(changes)) {
      if (value === null) next.delete(key)
      else next.set(key, value)
    }
    setParams(next, { replace: true })
    setLimit(PAGE_SIZE)
  }

  const total = data?.total ?? 0
  const truncated = data !== undefined && total > data.items.length

  let content
  if (error) {
    content = (
      <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void refetch()}>Retry</Button>}>
        The alerts could not be loaded: {error.message}
      </Alert>
    )
  } else if (isLoading || !data) {
    content = <ListSkeleton />
  } else if (data.items.length === 0) {
    content = (
      <Paper variant="outlined" sx={{ p: 2.5, display: 'flex', alignItems: 'center', gap: 1.5, bgcolor: 'background.paper' }} data-testid="alerts-empty">
        <CheckCircleOutlineIcon fontSize="small" sx={{ color: 'text.secondary' }} />
        <Typography color="textSecondary">{filter.empty}</Typography>
      </Paper>
    )
  } else {
    content = (
      <AlertList
        alerts={data.items}
        footer={truncated ? (
          <Stack direction="row" spacing={2} sx={{ alignItems: 'center', flexWrap: 'wrap', rowGap: 1 }}>
            <Typography variant="body2" color="textSecondary" data-testid="alerts-truncated">
              Showing {data.items.length} of {total}.{limit >= MAX_LIMIT ? ' Narrow the filter to see the rest.' : ''}
            </Typography>
            {limit < MAX_LIMIT ? (
              <Button size="small" variant="outlined" onClick={() => setLimit((current) => Math.min(current + PAGE_SIZE, MAX_LIMIT))}>
                Show more
              </Button>
            ) : null}
          </Stack>
        ) : undefined}
      />
    )
  }

  return (
    <Stack spacing={2}>
      {canManageDelivery ? <DeliverySettingsBox /> : null}
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.5} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
        <Box role="group" aria-label="Alert filter" sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
          {FILTERS.map((item) => (
            <Chip
              key={item.id}
              label={item.label}
              clickable
              aria-pressed={item.id === filter.id}
              color={item.id === filter.id ? 'primary' : 'default'}
              variant={item.id === filter.id ? 'filled' : 'outlined'}
              onClick={() => update({ filter: item.id === 'attention' ? null : item.id })}
            />
          ))}
        </Box>
        <TextField
          select
          label="Area"
          value={area ?? ''}
          onChange={(event) => update({ box: event.target.value || null })}
          sx={{ minWidth: 200 }}
          slotProps={{ select: { displayEmpty: true }, inputLabel: { shrink: true } }}
        >
          <MenuItem value="">All areas</MenuItem>
          {alertBoxSchema.options.map((option) => <MenuItem key={option} value={option}>{AREA_LABELS[option]}</MenuItem>)}
        </TextField>
      </Stack>
      {content}
    </Stack>
  )
}
