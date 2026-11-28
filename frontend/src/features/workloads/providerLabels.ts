import type { WorkloadProvider } from '../../contracts/workloadProvider'
import type { WorkloadProviderInfo } from '../../contracts/generated/workloads'

const FIRST_PARTY_LABELS: Partial<Record<WorkloadProvider, string>> = {
  kubernetes: 'Kubernetes',
  docker: 'Docker',
  manual: 'Manual (external gateway)',
}

export function providerLabel(
  provider: WorkloadProvider,
  catalog: ReadonlyArray<WorkloadProviderInfo> = [],
): string {
  return FIRST_PARTY_LABELS[provider] ?? catalog.find((p) => p.provider === provider)?.displayName ?? provider
}
