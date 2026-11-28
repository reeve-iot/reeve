import { expect } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { server } from '../../../test/server'
import type { PluginRepositoryRelease } from '../../../contracts/generated/plugins'
import { consentPreviewWire, consentProjectionWire, orchestratorResponseWire } from '../../../test/workloadWire'
import { unavailablePreview } from '../pluginUpdateDiff'

export const WIZARD_REPO_ID = '11111111-1111-1111-1111-111111111111'
export const WIZARD_PLUGIN_TYPE = 'acme/coordinator'
export const WIZARD_WORKLOAD_ID = 'coordinator'
export const WIZARD_PLUGIN_INSTANCE_ID = '77777777-7777-7777-7777-777777777777'

export const deploymentManifestJson = JSON.stringify({
  pluginTypeId: WIZARD_PLUGIN_TYPE,
  version: '1.0.0',
  displayName: 'Acme Coordinator',
  permissions: ['devices.read'],
  deployment: {
    schemaVersion: 1,
    workloads: [{ id: WIZARD_WORKLOAD_ID, displayName: 'Coordinator' }],
  },
})

export function deploymentRelease(
  overrides: Partial<PluginRepositoryRelease> = {},
): PluginRepositoryRelease {
  return {
    id: 'rel-deploy-1',
    repositoryId: WIZARD_REPO_ID,
    version: '1.0.0',
    releasedAtUtc: '2026-05-20T10:00:00Z',
    manifestJson: deploymentManifestJson,
    assetDownloadUrl: 'https://example/asset',
    sha256: 'deadbeefcafe',
    isYanked: false,
    createdAtUtc: '2026-05-20T10:00:00Z',
    ...overrides,
  }
}

export function installResponse(
  overrides: Record<string, unknown> = {},
): Record<string, unknown> {
  return {
    pluginTypeId: WIZARD_PLUGIN_TYPE,
    version: '1.0.0',
    assemblyPath: '/plugins/acme-coordinator/Reeve.Plugins.AcmeCoordinator.dll',
    ...overrides,
  }
}

export function workloadInstance(
  overrides: Record<string, unknown> = {},
): Record<string, unknown> {
  return {
    id: '88888888-8888-8888-8888-888888888888',
    pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
    pluginTypeId: WIZARD_PLUGIN_TYPE,
    workloadId: WIZARD_WORKLOAD_ID,
    kind: null,
    provider: 'Kubernetes',
    state: 'Deploying',
    stateReason: 'Scheduling',
    stateMessage: 'Pulling the container image…',
    provisioningPercent: null,
    desiredSpecHash: null,
    appliedSpecHash: null,
    observeOnly: false,
    restartCount: 0,
    lastHealthyAtUtc: null,
    resolvedParameters: {},
    ...overrides,
  }
}

export function unavailableUpdatePreview(): Record<string, unknown> {
  return unavailablePreview({
    error: 'diff unavailable in this fixture',
    pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
  })
}

export function emptyGrantResponse(): Record<string, unknown> {
  return {
    instanceId: WIZARD_PLUGIN_INSTANCE_ID,
    repositoryId: WIZARD_REPO_ID,
    pluginTypeId: WIZARD_PLUGIN_TYPE,
    permissions: [],
    deviceTypesRequested: [],
    deviceTypesGranted: [],
    allDeviceTypesGranted: false,
    missingRequiredCodes: [],
    hostsRequested: [],
    hostsGranted: [],
    allHostsGranted: false,
  }
}

export function workloadListResponse(
  instances: Record<string, unknown>[] = [workloadInstance()],
): Record<string, unknown> {
  return { instances, pluginHealth: [] }
}

export function createdInstanceResponse(
  overrides: Record<string, unknown> = {},
): Record<string, unknown> {
  return {
    id: WIZARD_PLUGIN_INSTANCE_ID,
    pluginTypeId: WIZARD_PLUGIN_TYPE,
    pluginDisplayName: 'Acme Coordinator',
    displayName: 'Acme Coordinator',
    isEnabled: false,
    healthStatus: 'Unknown',
    lastSuccessfulCheckAtUtc: null,
    healthMessage: null,
    createdAtUtc: '2026-05-20T10:00:00Z',
    config: {},
    signatureStatus: 0,
    ...overrides,
  }
}

export function stubWizardEndpoints(): void {
  server.use(
    http.post('/api/plugins/instances', () => HttpResponse.json(createdInstanceResponse())),
    http.post('/api/workloads/install-preview/consent', () =>
      HttpResponse.json(
        consentPreviewWire({
          repositoryId: WIZARD_REPO_ID,
          pluginTypeId: WIZARD_PLUGIN_TYPE,
          workloads: [consentProjectionWire({ workloadId: WIZARD_WORKLOAD_ID })],
        }),
      ),
    ),
    http.get('/api/integrations/workload-orchestrator', () =>
      HttpResponse.json(orchestratorResponseWire()),
    ),
    http.post('/api/workloads/install-preview/preflight', () =>
      HttpResponse.json({
        ok: true,
        error: null,
        provider: 'kubernetes',
        workloads: [],
        allPassed: true,
        hasBlockingError: false,
      }),
    ),
    http.get('/api/workloads/retained-volumes', () => HttpResponse.json({ items: [] })),
  )
}

export async function driveToDeploy(): Promise<void> {
  await userEvent.click(await screen.findByTestId('consent-ack'))
  for (let i = 0; i < 6 && !screen.queryByTestId('workload-deploy-button'); i++) {
    const next = screen.queryByTestId('wizard-next') as HTMLButtonElement | null
    if (!next) break
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)
  }
  await screen.findByTestId('workload-deploy-button')
}
