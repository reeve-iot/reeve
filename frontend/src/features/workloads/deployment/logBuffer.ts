import type { WorkloadLogLine } from '../../../contracts/generated/workloads'

export const LOG_STREAM_BUFFER_LINES = 1000
export const LOG_FLUSH_DELAY_MS = 100

export function queueBounded(pending: WorkloadLogLine[], line: WorkloadLogLine): void {
  pending.push(line)
  if (pending.length > LOG_STREAM_BUFFER_LINES) pending.splice(0, pending.length - LOG_STREAM_BUFFER_LINES)
}

export function appendBounded(prev: WorkloadLogLine[], batch: WorkloadLogLine[]): WorkloadLogLine[] {
  const next = prev.concat(batch)
  return next.length > LOG_STREAM_BUFFER_LINES ? next.slice(next.length - LOG_STREAM_BUFFER_LINES) : next
}
