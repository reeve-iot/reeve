import type { Alert } from '../../contracts/alertContracts'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { systemGatewayDetailSchema, systemPluginsDetailSchema, systemWorkloadsDetailSchema } from '../../contracts/generated/ops'
import { useAuthStore } from '../auth/authStore'
import { unclaimedByPlugins, unclaimedByWorkloads } from './alertClaims'
import { detailOf } from './detailOf'
import { BoxesSkeleton, BoxStack, SystemTab, type BoxEntry } from './BoxStack'
import { isProblemBox } from './boxCatalog'
import { useBoxAlerts } from './useBoxAlerts'
import { useRollEntry } from './useRollEntry'
import { GatewayBody, PluginsBody, WorkloadsBody } from './PluginsWorkloadsBodies'
import { usePluginsBoxFact } from './usePluginNames'
import { useSystemStatus } from './useSystemStatus'

const BOX_IDS = ['plugins', 'workloads', 'gateway', 'version'] as const

type BodyAlerts = readonly Alert[] | undefined

interface EntryContext {
  withUpdates: (box: SystemStatusBox) => SystemStatusBox
  canDecide: boolean
  pluginAlerts: BodyAlerts
  workloadAlerts: BodyAlerts
}

function pluginsEntry(found: SystemStatusBox, context: EntryContext): BoxEntry {
  const entry: BoxEntry = { box: found }
  const detail = detailOf(found, systemPluginsDetailSchema)
  if (detail && (detail.faults.length > 0 || detail.waitingForSecrets.length > 0 || (detail.unhealthy ?? []).length > 0)) entry.body = <PluginsBody detail={detail} alerts={context.pluginAlerts} />
  entry.box = context.withUpdates(found)
  entry.alerts = { skip: (alert) => unclaimedByPlugins([alert], detail).length === 0 }
  return entry
}

function workloadsEntry(found: SystemStatusBox, context: EntryContext): BoxEntry {
  const entry: BoxEntry = { box: found }
  const detail = detailOf(found, systemWorkloadsDetailSchema)
  if (detail && (detail.workloads.length > 0 || detail.volumesAwaitingDecision > 0)) entry.body = <WorkloadsBody detail={detail} canDecide={context.canDecide} alerts={context.workloadAlerts} />
  entry.alerts = { skip: (alert) => unclaimedByWorkloads([alert], detail).length === 0 }
  return entry
}

function gatewayEntry(found: SystemStatusBox): BoxEntry {
  const entry: BoxEntry = { box: found }
  const detail = detailOf(found, systemGatewayDetailSchema)
  if (detail && (detail.recentHandshakeFailures.length > 0 || detail.liveSessions.length > 0 || detail.totalInstancesWithDiagnostics > 0)) entry.body = <GatewayBody detail={detail} />
  return entry
}

function entryOf(id: (typeof BOX_IDS)[number], found: SystemStatusBox, context: EntryContext): BoxEntry {
  if (id === 'plugins') return pluginsEntry(found, context)
  if (id === 'workloads') return workloadsEntry(found, context)
  if (id === 'gateway') return gatewayEntry(found)
  return { box: found }
}

function Content() {
  const status = useSystemStatus()
  const roll = useRollEntry()
  const withUpdates = usePluginsBoxFact()
  const pluginsBox = status.data?.boxes.find((item) => item.id === 'plugins')
  const workloadsBox = status.data?.boxes.find((item) => item.id === 'workloads')
  const pluginAlerts = useBoxAlerts('plugins', !!pluginsBox && isProblemBox(pluginsBox)).data?.items
  const workloadAlerts = useBoxAlerts('workloads', !!workloadsBox && isProblemBox(workloadsBox)).data?.items
  const canDecide = useAuthStore((state) => state.user?.permissions.includes('workloads.approve') ?? false)

  if (!status.data) return status.error ? null : <BoxesSkeleton />

  const entries: BoxEntry[] = []
  for (const id of BOX_IDS) {
    const found = status.data.boxes.find((box) => box.id === id)
    if (!found) continue
    entries.push(entryOf(id, found, { withUpdates, canDecide, pluginAlerts, workloadAlerts }))
  }
  entries.push(roll)
  return <BoxStack entries={entries} />
}

export function PluginsWorkloadsTab() {
  return <SystemTab tabId="plugins"><Content /></SystemTab>
}
