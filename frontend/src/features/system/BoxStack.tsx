import type { ReactNode } from 'react'
import { Navigate } from 'react-router-dom'
import { Divider, Paper, Skeleton, Stack, Typography } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { useAuthStore } from '../auth/authStore'
import { AlertRows, AlertsLink, type AlertExtra } from './AlertRows'
import { BoxLine } from './BoxLine'
import { boxOrder, isProblemBox } from './boxCatalog'
import { LoadFailure } from './LoadFailure'
import { SYSTEM_BASE_PATH, SYSTEM_TABS } from './systemTabs'
import { useBoxAlerts } from './useBoxAlerts'

export { LoadFailure } from './LoadFailure'

const EMPTY_PERMISSIONS: readonly string[] = []

export interface BoxEntry {
  box: SystemStatusBox
  body?: ReactNode
  alerts?: {
    extra?: AlertExtra
    skip?: (alert: Alert) => boolean
    own?: boolean
  }
}

export function SystemTab({ tabId, children }: { tabId: string; children: ReactNode }) {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const tab = SYSTEM_TABS.find((item) => item.id === tabId)
  if (!tab || !tab.permissions.some((code) => permissions.includes(code))) return <Navigate to={SYSTEM_BASE_PATH} replace />
  return <>{children}</>
}

export function BoxesSkeleton() {
  return (
    <Paper variant="outlined" sx={{ p: 2.5 }} aria-busy="true" data-testid="boxes-loading">
      {[0, 1, 2].map((row) => <Skeleton key={row} variant="text" height={32} />)}
    </Paper>
  )
}

function HostedBoxLine({ entry }: { entry: BoxEntry }) {
  const { box, alerts: shaping } = entry
  const hosts = isProblemBox(box) && !shaping?.own
  const query = useBoxAlerts(box.id, hosts)
  let hosted: ReactNode = null
  if (hosts) {
    const items = (query.data?.items ?? []).filter((alert) => !shaping?.skip?.(alert))
    if (query.error) hosted = <LoadFailure what="The alerts" error={query.error} onRetry={() => void query.refetch()} />
    else if (!query.data) hosted = <Skeleton variant="text" height={36} aria-busy="true" data-testid="alerts-loading" />
    else if (items.length > 0) hosted = <Stack spacing={1}><AlertRows alerts={items} extra={shaping?.extra} /><AlertsLink boxId={box.id} /></Stack>
  }
  const body = hosted || entry.body ? <Stack spacing={1.5}>{hosted}{hosted && entry.body ? <Divider flexItem /> : null}{entry.body}</Stack> : null
  return <BoxLine box={box} body={body} />
}

export function BoxStack({ entries }: { entries: readonly BoxEntry[] }) {
  if (entries.length === 0) return <Typography color="textSecondary">No status areas are available to your account.</Typography>
  const sorted = [...entries].sort((a, b) => Number(isProblemBox(b.box)) - Number(isProblemBox(a.box)) || boxOrder(a.box.id) - boxOrder(b.box.id))
  return (
    <Paper variant="outlined" sx={{ bgcolor: 'background.paper', overflow: 'hidden' }}>
      <Stack divider={<Divider flexItem />} aria-label="Status areas" component="div">
        {sorted.map((entry) => <HostedBoxLine key={entry.box.id} entry={entry} />)}
      </Stack>
    </Paper>
  )
}
