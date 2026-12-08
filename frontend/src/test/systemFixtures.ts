import { http, HttpResponse } from 'msw'

let counter = 0

export function wireAlert(overrides: Record<string, unknown> = {}) {
  counter += 1
  const id = `00000000-0000-4000-8000-${String(counter).padStart(12, '0')}`
  return {
    id, kind: 'plugin.issue', box: 'PluginsAndWorkloads', lifecycle: 'Condition', severity: 'Error', state: 'Open', active: true,
    message: `Alert number ${counter}.`, fixHint: null, repairFlowId: null, docsPath: null, docsUrl: null, fixRoute: null,
    parameters: {}, pluginInstanceId: null, occurrence: 1, occurrenceCount: 1,
    firstSeenAtUtc: '2026-05-22T10:00:00Z', lastSeenAtUtc: '2026-05-22T10:00:00Z', resolvedAtUtc: null, attentionEpoch: 1,
    attentionSinceUtc: '2026-05-22T10:00:00Z', needsAttention: true, suppressed: false, acknowledged: false, acknowledgedBy: null,
    acknowledgedAtUtc: null, suppressions: [], canAct: true, metadataJson: null, ...overrides,
  }
}

export function alertPage(items: Record<string, unknown>[], total = items.length) {
  const criticalCount = items.filter((item) => item.severity === 'Critical').length
  return { items, total, attentionCount: total, criticalCount }
}

export function wireReplica(overrides: Record<string, unknown> = {}) {
  return {
    replicaId: 'reeve-0', bootState: 'Running', consecutiveFailures: 0, lastFailureUtc: null, lastFailureReason: null,
    buildVersion: '5.4.1', safeMode: false, safeModeReason: null, reportedAtUtc: '2026-05-22T10:00:00Z', expectedToReport: true, ...overrides,
  }
}

export function wireBox(id: string, state: 'Ok' | 'Attention' | 'Unavailable' | 'Information', fact: string, detail?: unknown) {
  return detail === undefined ? { id, state, fact } : { id, state, fact, detail }
}

export function statusResponse(overrides: Record<string, unknown> = {}) {
  return { statusLine: 'All clear', version: '5.4.1', sdkVersion: '1.4.0', incomplete: [] as string[], boxes: [] as unknown[], ...overrides }
}

export function wireDelivery(overrides: Record<string, unknown> = {}) {
  return {
    settings: { minSeverity: 'Error', sinkInstanceIds: [] as string[] },
    availableSinks: [] as { id: string; displayName: string; running: boolean; removed: boolean }[],
    lastFailureAtUtc: null as string | null,
    ...overrides,
  }
}

export const MAIL_SINK = { id: '11111111-1111-4111-8111-111111111111', displayName: 'Email', running: true, removed: false }
export const CHAT_SINK = { id: '22222222-2222-4222-8222-222222222222', displayName: 'Chat', running: true, removed: false }
export const REMOVED_SINK = { id: '44444444-4444-4444-8444-444444444444', displayName: '44444444-4444-4444-8444-444444444444', running: false, removed: true }

export function filedAlerts(filed: readonly { boxId: string; alert: Record<string, unknown> }[]) {
  return http.get('/api/alerts', ({ request }) => {
    const params = new URL(request.url).searchParams
    const boxId = params.get('boxId')
    const area = params.get('box')
    if (!boxId && !area) return HttpResponse.json(alertPage([]))
    return HttpResponse.json(alertPage(filed
      .filter((item) => (!boxId || item.boxId === boxId) && (!area || item.alert.box === area))
      .map((item) => item.alert)))
  })
}
