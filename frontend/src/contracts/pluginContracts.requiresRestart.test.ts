import { describe, expect, it } from 'vitest'
import { pluginInstanceResponseSchema } from './generated/plugins'

describe('pluginInstanceSchema requiresRestart', () => {
  const base = {
    id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    pluginTypeId: 'wasm.demo',
    pluginDisplayName: 'WASM Demo',
    displayName: 'Demo',
    isEnabled: true,
    healthStatus: 'Faulted',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: '2026-01-01T00:00:00Z',
    config: {},
    signatureStatus: 0,
  }

  it('defaults requiresRestart to false and restartReason to null when omitted', () => {
    const parsed = pluginInstanceResponseSchema.parse(base)
    expect(parsed.requiresRestart).toBe(false)
    expect(parsed.restartReason ?? null).toBeNull()
  })

  it('preserves a backend-sent requiresRestart=true with its reason', () => {
    const parsed = pluginInstanceResponseSchema.parse({
      ...base,
      requiresRestart: true,
      restartReason: 'unsupported ABI 0.5.0',
    })
    expect(parsed.requiresRestart).toBe(true)
    expect(parsed.restartReason).toBe('unsupported ABI 0.5.0')
  })

  it('defaults artifactRejectedReason to null when absent', () => {
    expect(pluginInstanceResponseSchema.parse(base).artifactRejectedReason).toBeNull()
  })

  it('round-trips artifactRejectedReason when present', () => {
    const parsed = pluginInstanceResponseSchema.parse({ ...base, artifactRejectedReason: 'echo_mismatch' })
    expect(parsed.artifactRejectedReason).toBe('echo_mismatch')
  })

  it('defaults hostUpgradeReason to null and preserves the version pair when sent', () => {
    expect(pluginInstanceResponseSchema.parse(base).hostUpgradeReason).toBeNull()
    expect(pluginInstanceResponseSchema.parse({
      ...base,
      hostUpgradeReason: 'Manifest requires backend >= 2.39.0; running host is 2.37.1.',
    }).hostUpgradeReason).toContain('2.39.0')
  })
})
