import { Link as RouterLink } from 'react-router-dom'
import { useQuery } from '@tanstack/react-query'
import { Link, Stack, Typography } from '@mui/material'
import type { Alert } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { DisabledAutomationNotice } from '../alerts/DisabledAutomationNotice'
import { FINDING_OBJECT_LABELS, findingEditorRoute } from '../alerts/findingLinks'
import { useCanViewModelFindings, useModelFindings } from '../alerts/useModelFindings'
import { BoxesSkeleton, BoxStack, LoadFailure, SystemTab, type BoxEntry } from './BoxStack'
import { useSystemStatus } from './useSystemStatus'

const BOX_IDS = ['automations', 'devices'] as const

function AutomationState({ alert }: { alert: Alert }) {
  const automationId = alert.parameters.automationId
  const query = useQuery({
    queryKey: queryKeys.automation(automationId ?? ''),
    queryFn: () => apiClient.automations.get(automationId as string),
    enabled: !!automationId,
    retry: false,
  })
  if (query.isError) return <LoadFailure what="The automation" error={query.error} onRetry={() => void query.refetch()} />
  const automation = query.data
  if (!automation || automation.isEnabled) return null
  return (
    <DisabledAutomationNotice
      automationId={automation.id}
      reason={automation.disabledReason}
      detail={automation.disabledDetail}
      modelBlocked={automation.modelDisabled}
      repairable={automation.repairable && alert.canAct}
    />
  )
}

function DeviceFindings({ deviceId }: { deviceId: string }) {
  const canView = useCanViewModelFindings()
  const query = useModelFindings({ deviceId })
  if (!canView) return null
  if (query.isError) return <LoadFailure what="The findings" error={query.error} onRetry={() => void query.refetch()} />
  if (!query.data) return null
  const errors = query.data.filter((finding) => finding.severity === 'Error')
  const warnings = query.data.length - errors.length
  if (errors.length === 0 && warnings === 0) return null
  return (
    <Stack spacing={0.5} aria-label="Objects that refer to missing features" component="section">
      {errors.length > 0 ? (
        <Stack component="ul" spacing={0.25} sx={{ listStyle: 'none', m: 0, p: 0 }}>
          {errors.map((finding) => (
            <Typography key={finding.id} component="li" variant="body2" sx={{ overflowWrap: 'anywhere' }}>
              <Link component={RouterLink} to={findingEditorRoute(finding)}>{finding.objectName ?? FINDING_OBJECT_LABELS[finding.objectType]}</Link>
              {': '}<span>{finding.message}</span>
            </Typography>
          ))}
        </Stack>
      ) : null}
      {warnings > 0 ? (
        <Typography variant="caption" color="textSecondary">{warnings === 1 ? '1 warning' : `${warnings} warnings`}</Typography>
      ) : null}
    </Stack>
  )
}

function alertExtra(alert: Alert) {
  if (alert.kind === 'automation.disabled') return <AutomationState alert={alert} />
  return alert.kind === 'device.dependencies_broken' && alert.parameters.deviceId ? <DeviceFindings deviceId={alert.parameters.deviceId} /> : null
}

function Content() {
  const status = useSystemStatus()
  if (!status.data) return status.error ? null : <BoxesSkeleton />
  const entries: BoxEntry[] = []
  for (const id of BOX_IDS) {
    const box = status.data.boxes.find((item) => item.id === id)
    if (!box) continue
    entries.push({ box, alerts: { extra: alertExtra } })
  }
  return <BoxStack entries={entries} />
}

export function AutomationsDevicesTab() {
  return <SystemTab tabId="automations"><Content /></SystemTab>
}
