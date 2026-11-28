import { describe, expect, it } from 'vitest'
import type { z } from 'zod'

import { workloadArtifactResponseSchema, workloadProviderProbeResultSchema } from './generated/workloads'

type Path = (string | number)[]

const item = (workloadId: string, error: string | null, secretOneLiner: string | null) => ({
  workloadId,
  format: 'compose',
  primaryContent: 'services: {}',
  error,
  secretOneLiner,
  notes: ['Behind a reverse proxy, forward the WebSocket upgrade.'],
})

const artifactHead = {
  instanceId: '6f1c2a4e-3b5d-4c7e-9a1f-2d3e4f5a6b7c',
  format: 'compose',
  externalGatewayUrl: 'ws://gw.example',
  externalGatewayUrlWarnings: ['The gateway URL is not TLS.'],
  tokenRevealed: false,
}

const artifactVariants: Record<string, Record<string, unknown>> = {
  plain: { ...artifactHead, workloads: [item('controller', null, null)] },
  revealed: { ...artifactHead, tokenRevealed: true, workloads: [item('controller', null, 'kubectl create secret …')] },
  'item-error': {
    ...artifactHead,
    workloads: [item('controller', null, null), item('bridge', 'render failed', null)],
  },
}

const probe = (overrides: Record<string, unknown>) => ({
  provider: 'docker',
  probeAvailable: true,
  message: null,
  canListNodes: null,
  storageClasses: null,
  psaEnforcementLabels: null,
  apiServerReachable: null,
  connectionFailed: null,
  dockerApiVersion: null,
  registryPullAuthResult: null,
  gatewayReachable: null,
  webSocketUpgradeSupported: null,
  warnings: null,
  ...overrides,
})

const probeVariants: Record<string, Record<string, unknown>> = {
  docker: probe({ message: 'Docker 27.1', dockerApiVersion: '1.46', registryPullAuthResult: 'anonymous' }),
  kubernetes: probe({
    provider: 'kubernetes',
    canListNodes: true,
    storageClasses: ['local-path'],
    psaEnforcementLabels: { enforce: 'privileged' },
    apiServerReachable: true,
    connectionFailed: false,
  }),
  manual: probe({
    provider: 'manual',
    message: 'The gateway answered the upgrade.',
    gatewayReachable: true,
    webSocketUpgradeSupported: true,
    warnings: ['The gateway URL is not TLS.'],
  }),
}

function paths(value: unknown, prefix: Path = []): Path[] {
  if (Array.isArray(value)) {
    return [prefix, ...value.flatMap((v, i) => (typeof v === 'object' && v !== null ? paths(v, [...prefix, i]) : []))]
  }
  if (typeof value === 'object' && value !== null) {
    const own = Object.entries(value).flatMap(([k, v]) => paths(v, [...prefix, k]))
    return prefix.length === 0 ? own : [prefix, ...own]
  }
  return [prefix]
}

function withValueAt(payload: Record<string, unknown>, path: Path, value: unknown): Record<string, unknown> {
  const copy = structuredClone(payload)
  let cursor = copy as Record<string | number, unknown>
  for (const step of path.slice(0, -1)) cursor = cursor[step] as Record<string | number, unknown>
  cursor[path[path.length - 1]] = value
  return copy
}

const label = (path: Path) => path.map((p) => (typeof p === 'number' ? `[${p}]` : `.${p}`)).join('').slice(1)

function pinKeySet(name: string, schema: z.ZodType, variants: Record<string, Record<string, unknown>>) {
  describe(name, () => {
    for (const [variant, payload] of Object.entries(variants)) {
      it(`${variant}: parses and keeps every key`, () => {
        expect(schema.parse(payload)).toEqual(payload)
      })

      for (const path of paths(payload)) {
        it(`${variant}: reads ${label(path)}`, () => {
          expect(schema.safeParse(withValueAt(payload, path, 42)).success).toBe(false)
        })
      }
    }
  })
}

pinKeySet('workloadArtifactResponseSchema keeps the reference key set', workloadArtifactResponseSchema, artifactVariants)
pinKeySet('workloadProviderProbeResultSchema keeps the reference key set', workloadProviderProbeResultSchema, probeVariants)
