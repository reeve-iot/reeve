import { Link as RouterLink } from 'react-router-dom'
import { Alert, Box, Button, Divider, Link, Paper, Skeleton, Stack, Typography } from '@mui/material'
import { AlertList } from '../alerts/AlertList'
import { ATTENTION_LIST_SIZE, useAttention, useSuppressionTally } from '../alerts/useAttention'
import { BoxLine } from './BoxLine'
import { ManagedConfigurationSection } from './ManagedConfigurationSection'
import { boxOrder, isOverviewBox, isProblemBox } from './boxCatalog'
import { SYSTEM_BASE_PATH } from './systemTabs'
import { usePluginsBoxFact } from './usePluginNames'
import { useSystemStatus } from './useSystemStatus'

function AttentionSection() {
  const { query, items, count } = useAttention()
  if (query.error) {
    return (
      <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void query.refetch()}>Retry</Button>}>
        The alerts could not be loaded: {query.error.message}
      </Alert>
    )
  }
  if (query.isLoading) {
    return (
      <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="attention-loading">
        <Skeleton variant="text" width="60%" />
        <Skeleton variant="text" width="40%" />
      </Paper>
    )
  }
  if (items.length === 0) return null
  return (
    <AlertList
      alerts={items}
      header={<Typography variant="subtitle1" component="h3" sx={{ fontWeight: 700 }}>Needs attention</Typography>}
      footer={count > ATTENTION_LIST_SIZE ? (
        <Typography variant="body2" color="textSecondary" data-testid="attention-more">
          Showing {items.length} of {count}.{' '}
          <Link component={RouterLink} to={`${SYSTEM_BASE_PATH}/alerts`}>See all alerts</Link>
        </Typography>
      ) : undefined}
    />
  )
}

function SuppressedLine() {
  const tally = useSuppressionTally()
  const parts = [
    tally.acknowledged > 0 ? `${tally.acknowledged} acknowledged` : null,
    tally.snoozed > 0 ? `${tally.snoozed} snoozed` : null,
    tally.silenced > 0 ? `${tally.silenced} silenced` : null,
  ].filter((part): part is string => part !== null)
  if (parts.length === 0) return null
  return (
    <Typography variant="body2" color="textSecondary" data-testid="suppressed-line">
      {parts.join(' · ')}{' · '}
      <Link component={RouterLink} to={`${SYSTEM_BASE_PATH}/alerts?filter=${tally.acknowledged > 0 ? 'acknowledged' : tally.snoozed > 0 ? 'snoozed' : 'silenced'}`}>Show</Link>
    </Typography>
  )
}

function BoxesSection() {
  const { data, isLoading, error } = useSystemStatus()
  const withUpdates = usePluginsBoxFact()
  if (error) return null
  if (isLoading || !data) {
    return (
      <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="boxes-loading">
        {[0, 1, 2].map((row) => <Skeleton key={row} variant="text" height={32} />)}
      </Paper>
    )
  }
  const boxes = data.boxes.filter((box) => isOverviewBox(box.id)).sort((a, b) => Number(isProblemBox(b)) - Number(isProblemBox(a)) || boxOrder(a.id) - boxOrder(b.id))
  if (boxes.length === 0) {
    return <Typography color="textSecondary">No status areas are available to your account.</Typography>
  }
  return (
    <Paper variant="outlined" sx={{ bgcolor: 'background.paper', overflow: 'hidden' }}>
      <Stack divider={<Divider flexItem />} aria-label="Status areas" component="div">
        {boxes.map((box) => <BoxLine key={box.id} box={withUpdates(box)} />)}
      </Stack>
    </Paper>
  )
}

export function OverviewTab() {
  return (
    <Stack spacing={2.5}>
      <AttentionSection />
      <BoxesSection />
      <ManagedConfigurationSection />
      <Box><SuppressedLine /></Box>
    </Stack>
  )
}
