import type { AlertDeliveryResponse } from '../../contracts/alertContracts'
import { formatTimestamp } from '../../lib/formatDate'

export function deliveryFact(response: AlertDeliveryResponse): string {
  const { settings, lastFailureAtUtc } = response
  const removed = new Set(response.availableSinks.filter((sink) => sink.removed).map((sink) => sink.id))
  const count = settings.sinkInstanceIds.filter((id) => !removed.has(id)).length
  const base = count === 0 ? 'Off' : `${count} ${count === 1 ? 'sink' : 'sinks'}, from ${settings.minSeverity}`
  return lastFailureAtUtc ? `${base} · last failure ${formatTimestamp(lastFailureAtUtc, { variant: 'absolute' })}` : base
}
