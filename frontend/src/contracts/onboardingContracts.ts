import type { DemoContentSeedStatusResponse } from './generated/ops'

export function isDemoRunActive(status: DemoContentSeedStatusResponse | undefined): boolean {
  return status?.state === 'queued' || status?.state === 'running'
}
