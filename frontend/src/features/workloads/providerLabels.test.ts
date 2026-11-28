import { describe, expect, it } from 'vitest'
import type { WorkloadProviderInfo } from '../../contracts/generated/workloads'
import { providerLabel } from './providerLabels'

const catalog: WorkloadProviderInfo[] = [
  { provider: 'nomad', displayName: 'HashiCorp Nomad', compiledIn: true },
  { provider: 'podman', displayName: null, compiledIn: true },
  { provider: 'manual', displayName: 'Manual', compiledIn: true },
]

describe('providerLabel', () => {
  it('keeps the hand-written name of a first-party provider over the catalog', () => {
    expect(providerLabel('manual', catalog)).toBe('Manual (external gateway)')
    expect(providerLabel('kubernetes')).toBe('Kubernetes')
  })

  it("names a package's provider by the displayName the catalog carries", () => {
    expect(providerLabel('nomad', catalog)).toBe('HashiCorp Nomad')
  })

  it('falls back to the id when the provider declares no name or is not in the catalog', () => {
    expect(providerLabel('podman', catalog)).toBe('podman')
    expect(providerLabel('swarm', catalog)).toBe('swarm')
    expect(providerLabel('nomad')).toBe('nomad')
  })
})
