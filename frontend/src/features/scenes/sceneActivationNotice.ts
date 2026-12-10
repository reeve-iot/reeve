import { pluralize } from '../../lib/plural'

export interface SceneActivationOutcome {
  dispatchedActionCount: number
  skippedActions: ReadonlyArray<{ deviceId: string; reason: string }>
}

export interface SceneActivationNotice {
  message: string
  severity: 'success' | 'warning' | 'error'
}

const REASON_LABELS: Record<string, { operator: string; resident: string }> = {
  DeviceOffline: { operator: 'offline', resident: 'offline' },
  CommandFailed: { operator: 'not carried out', resident: 'did not carry out the command' },
  DeviceTimeout: { operator: 'no answer', resident: 'did not respond' },
  DeviceAccessDenied: { operator: 'not permitted', resident: 'not available to you' },
  DeviceNotFound: { operator: 'device removed', resident: 'removed' },
  ValidationRejected: { operator: 'refused', resident: 'could not take the setting' },
  UnparseableValue: { operator: 'invalid value', resident: 'could not take the setting' },
  TypedCommandsNotSupported: { operator: 'unsupported', resident: 'could not take the setting' },
}

function countByLabel(entries: ReadonlyArray<[label: string, key: string]>): Array<[string, number]> {
  const keys = new Map<string, Set<string>>()
  for (const [label, key] of entries) {
    keys.set(label, (keys.get(label) ?? new Set()).add(key))
  }
  return [...keys].map(([label, set]) => [label, set.size])
}

export function describeSceneActivation(
  result: SceneActivationOutcome,
  wording: 'resident' | 'operator',
): SceneActivationNotice {
  const skipped = result.skippedActions
  if (skipped.length === 0) {
    return { message: wording === 'resident' ? 'Scene activated' : 'Scene activated successfully', severity: 'success' }
  }

  const none = result.dispatchedActionCount === 0
  const lead = none ? 'Scene not activated' : 'Scene partly activated'
  const severity = none ? 'error' : 'warning'
  if (wording === 'resident') {
    const parts = countByLabel(skipped.map(({ deviceId, reason }) => [REASON_LABELS[reason]?.resident ?? 'skipped', deviceId]))
    return { message: `${lead} — ${parts.map(([label, count]) => pluralize(count, 'device') + ' ' + label).join(', ')}`, severity }
  }

  const total = result.dispatchedActionCount + skipped.length
  const count = !none
    ? `${String(skipped.length)} of ${pluralize(total, 'action')}`
    : total === 1 ? 'its action' : `all ${pluralize(total, 'action')}`
  const reasons = countByLabel(skipped.map(({ reason }, index) => [REASON_LABELS[reason]?.operator ?? reason, String(index)]))
  return { message: `${lead} — ${count} skipped (${reasons.map(([label, n]) => String(n) + ' ' + label).join(', ')})`, severity }
}
