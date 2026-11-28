import type { WorkloadProvider } from '../../contracts/workloadProvider'

const ORPHAN_CHECK_PROVIDERS: ReadonlySet<WorkloadProvider> = new Set(['docker'])

export function providerHasOrphanCheck(provider: WorkloadProvider): boolean {
  return ORPHAN_CHECK_PROVIDERS.has(provider)
}
