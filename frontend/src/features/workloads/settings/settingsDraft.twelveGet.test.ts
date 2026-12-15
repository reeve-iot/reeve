import { describe, expect, it } from 'vitest'

import { buildDockerEntry, buildKubernetesEntry, buildManualEntry, draftFromSettings, settingsFromResponse } from './settingsDraft'
import { workloadOrchestratorSettingsWritableSchema } from '../../../contracts/workloadContracts'
import { workloadSettingsResponseSchema } from '../../../contracts/generated/workloads'

const dockerUrl = 'ws://10.0.0.5:5000'
const manualUrl = 'wss://reeve.example'

function get(providers: Record<string, unknown>) {
  return {
    settings: { provider: 'docker', providers, allowUnpinnedImages: false, mirrors: [], reconciliationPaused: false },
    effectiveProvider: 'docker',
    autoDetected: false,
    providers: [{ provider: 'docker', displayName: 'Docker', compiledIn: true, unavailableReason: null, features: {} }],
    workloadProviders: { providers },
    workloadOrchestrator: { provider: 'docker', allowUnpinnedImages: false, mirrors: [] },
    reconciliationPaused: false,
  }
}

const kubernetesEntry = { namespace: 'reeve-workloads', allowUnpinnedImages: false }

function draftFrom(body: unknown) {
  const response = workloadSettingsResponseSchema.parse(body)
  const writable = workloadOrchestratorSettingsWritableSchema.safeParse(settingsFromResponse(response))
  expect(writable.success).toBe(true)
  return draftFromSettings(writable.data!)
}

describe('the settings page on a GET with the provider entries and the selection', () => {
  it('parses an absent URL key, a null provider entry and a kubernetes entry', () => {
    expect(() =>
      draftFrom(get({ docker: { networkName: 'reeve' }, kubernetes: kubernetesEntry, manual: {}, podman: null })),
    ).not.toThrow()
  })

  it('reads each gateway URL from its provider entry and writes it back into the same entry', () => {
    const draft = draftFrom(
      get({
        docker: { networkName: 'reeve', gatewayUrl: dockerUrl },
        kubernetes: { ...kubernetesEntry, gatewayUrl: dockerUrl },
        manual: { externalGatewayUrl: manualUrl },
      }),
    )

    expect(buildDockerEntry(draft).gatewayUrl).toBe(dockerUrl)
    expect(buildKubernetesEntry(draft).gatewayUrl).toBe(dockerUrl)
    expect(buildManualEntry(draft)).toEqual({ externalGatewayUrl: manualUrl })
  })

  it('reads a provider entry that is absent as blank fields, which build an all-null entry', () => {
    const draft = draftFrom(get({ docker: { networkName: 'reeve' } }))

    expect(draft.kubernetes.gatewayUrl).toBe('')
    expect(buildKubernetesEntry(draft).gatewayUrl).toBeNull()
    expect(buildManualEntry(draft)).toEqual({ externalGatewayUrl: null })
  })
})
