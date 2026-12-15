import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { server } from '../../test/server'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { PluginInstallDialog } from './PluginInstallDialog'
import {
  WIZARD_PLUGIN_INSTANCE_ID,
  WIZARD_PLUGIN_TYPE,
  WIZARD_REPO_ID,
  WIZARD_WORKLOAD_ID,
  deploymentManifestJson,
  installResponse,
  stubWizardEndpoints,
  workloadListResponse,
} from './__testutils__/wizard'
import { consentPreviewWire, consentProjectionWire } from '../../test/workloadWire'

const deploymentManifestWithAnyHostJson = JSON.stringify({
  ...(JSON.parse(deploymentManifestJson) as Record<string, unknown>),
  hosts: ['*'],
})

const deploymentManifestWithNetworkParamsJson = JSON.stringify({
  ...(JSON.parse(deploymentManifestJson) as Record<string, unknown>),
  deployment: {
    schemaVersion: 1,
    workloads: [
      {
        id: WIZARD_WORKLOAD_ID,
        displayName: 'Coordinator',
        parameters: [
          { name: 'network.mode', type: 'text', displayName: 'Network mode', default: 'cluster' },
          { name: 'network.attachments', type: 'text', displayName: 'Attachments', default: '' },
        ],
      },
    ],
  },
})

function stubPrivilegedFinalConsent(): void {
  server.use(
    http.post('/api/workloads/install-preview/consent', () =>
      HttpResponse.json(
        consentPreviewWire({
          repositoryId: WIZARD_REPO_ID,
          pluginTypeId: WIZARD_PLUGIN_TYPE,
          workloads: [
            consentProjectionWire({
              workloadId: WIZARD_WORKLOAD_ID,
              privileges: [
                { code: 'runAsRoot', label: 'Runs the container process as root (UID 0)', severity: 'danger' },
                { code: 'hostNetwork', label: 'Shares the host network stack', severity: 'danger' },
              ],
            }),
          ],
        }),
      ),
    ),
  )
}

function workloadDiff(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    workloadId: WIZARD_WORKLOAD_ID,
    isAdded: false,
    fromDigest: 'sha256:old',
    toDigest: 'sha256:new',
    digestChanged: true,
    securityChange: 'Unchanged',
    escalations: [],
    narrowings: [],
    informationalChanges: [],
    fromProtocolVersion: '1.0',
    toProtocolVersion: '1.0',
    protocolFloorRaised: false,
    protocolUnparseable: false,
    addedPrivileges: [],
    apiSchemaChanged: false,
    apiSchemaUnparseable: false,
    fromApiSchema: null,
    toApiSchema: null,
    newRequiredParameters: [],
    addedWorkloadRequiresApproval: false,
    fromResources: null,
    toResources: null,
    resourcesChanged: false,
    operatorResourceOverrides: null,
    ...overrides,
  }
}

function cleanPreview(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    ok: true,
    error: null,
    pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID,
    fromVersion: '0.9.0',
    toVersion: '1.0.0',
    workloads: [workloadDiff()],
    addedWorkloadIds: [],
    removedWorkloadIds: [],
    anySecurityEscalation: false,
    anyProtocolFloorRaised: false,
    anyProtocolUnparseable: false,
    anyApiSchemaChanged: false,
    anyApiSchemaUnparseable: false,
    anyNewRequiredParameters: false,
    anyAddedWorkloadRequiresApproval: false,
    requiresApprove: false,
    informationalNotes: [],
    instances: [],
    ...overrides,
  }
}

function addedWorkloadPreview(): Record<string, unknown> {
  return cleanPreview({
    workloads: [
      workloadDiff(),
      workloadDiff({ workloadId: 'sidecar', isAdded: true, fromDigest: null, digestChanged: false }),
    ],
    addedWorkloadIds: ['sidecar'],
  })
}

function escalatingPreview(): Record<string, unknown> {
  return cleanPreview({
    workloads: [workloadDiff({ securityChange: 'Escalation', escalations: ['hostNetwork'] })],
    anySecurityEscalation: true,
    requiresApprove: true,
  })
}

function currentPermissions(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    instanceId: WIZARD_PLUGIN_INSTANCE_ID,
    repositoryId: WIZARD_REPO_ID,
    pluginTypeId: WIZARD_PLUGIN_TYPE,
    permissions: [{ code: 'devices.read', requested: true, required: false, granted: true }],
    deviceTypesRequested: [],
    deviceTypesGranted: [],
    allDeviceTypesGranted: false,
    missingRequiredCodes: [],
    hostsRequested: [],
    hostsGranted: [],
    allHostsGranted: false,
    ...overrides,
  }
}

function stepLabels(): string[] {
  return Array.from(document.querySelectorAll('.MuiStepLabel-label')).map((el) => el.textContent ?? '')
}

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function renderWizardUpdate(manifestJson: string = deploymentManifestJson) {
  return wrap(
    <PluginInstallDialog
      open
      seedKey={`update-${WIZARD_PLUGIN_INSTANCE_ID}-1.0.0`}
      repositoryId={WIZARD_REPO_ID}
      version="1.0.0"
      manifestJson={manifestJson}
      title="Update to v1.0.0"
      target={{ kind: 'changeVersion', instance: { pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID, displayName: 'My Coordinator', isEnabled: true, currentVersion: '0.9.0' } }}
      currentVersion="0.9.0"
      onClose={() => {}}
    />,
  )
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  stubWizardEndpoints()
  vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
  vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(cleanPreview() as never)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(currentPermissions() as never)
})

describe('update wizard — steps driven by the backend privilege diff', () => {
  it('collapses a CLEAN update to a single Deploy screen', async () => {
    renderWizardUpdate()

    expect(await screen.findByTestId('update-clean-summary')).toBeInTheDocument()
    expect(stepLabels()).toEqual(['Deploy'])
    expect(screen.queryByTestId('wizard-next')).not.toBeInTheDocument()
    expect(screen.queryByTestId('update-consent-escalations')).not.toBeInTheDocument()
    expect(screen.queryByTestId('consent-ack')).not.toBeInTheDocument()
  })

  it('lets the operator leave a resources-only update, which is otherwise a dead end', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(cleanPreview({
      workloads: [workloadDiff({
        fromResources: { limitsCpu: '100m' },
        toResources: { limitsCpu: '250m' },
        operatorResourceOverrides: { limitsCpu: '50m' },
        resourcesChanged: true,
      })],
    }) as never)

    renderWizardUpdate()

    expect(await screen.findByTestId('resources-update-step')).toBeInTheDocument()
    expect(stepLabels()).toEqual(['Resources', 'Deploy'])
    await waitFor(() => expect(screen.getByTestId('wizard-next')).toBeEnabled())
  })

  it('auto-acknowledges the deployment consent on a clean diff', async () => {
    const install = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ workloadConsentAcknowledged: true })
  })

  it('aCleanUpdateOfAnUnplacedTypeCannotDeployBeforeAPoolIsChosen', async () => {
    server.use(
      http.get('/api/plugins/types', () => HttpResponse.json([
        { pluginTypeId: WIZARD_PLUGIN_TYPE, displayName: 'Coordinator', description: '', category: 'x', instanceCount: 1, isLoaded: true, loadError: null, configurationSchema: [], poolId: null, runsInPool: true },
      ])),
      http.get('/api/plugins/pools', () => HttpResponse.json([
        { id: 'attic', name: 'attic pool', connected: true, since: '2026-05-20T10:00:00Z', replicaId: null, build: '1.0.0', types: [], requiredProcesses: 1, hostReplicaId: null, isDefault: false },
      ])),
    )
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    const reason = await screen.findByTestId('deploy-pool-blocking-reason')
    await waitFor(() => expect(reason).toHaveTextContent('Choose the pool this plugin type runs in.'))
    expect(screen.getByTestId('workload-deploy-button')).toBeDisabled()
    expect(install).not.toHaveBeenCalled()

    fireEvent.mouseDown(within(screen.getByTestId('pool-picker')).getByRole('combobox'))
    await userEvent.click((await screen.findAllByRole('option'))[0])
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    expect(screen.queryByTestId('deploy-pool-blocking-reason')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ poolId: 'attic' })
  })

  it('shows a loading gate instead of FLASHING the consent step while the diff loads', async () => {
    let resolvePreview: (value: unknown) => void = () => {}
    vi.spyOn(apiClient.workloads.updates, 'preview').mockReturnValue(
      new Promise((resolve) => { resolvePreview = resolve }) as never,
    )
    renderWizardUpdate()

    expect(await screen.findByTestId('update-diff-loading')).toBeInTheDocument()
    expect(stepLabels()).toEqual([])
    expect(screen.queryByTestId('update-consent-escalations')).not.toBeInTheDocument()
    expect(screen.queryByTestId('consent-ack')).not.toBeInTheDocument()
    expect(screen.queryByTestId('workload-deploy-button')).not.toBeInTheDocument()

    resolvePreview(cleanPreview())

    expect(await screen.findByTestId('update-clean-summary')).toBeInTheDocument()
    expect(stepLabels()).toEqual(['Deploy'])
    expect(screen.queryByTestId('update-diff-loading')).not.toBeInTheDocument()
  })

  it('shows the consent step with the escalation when the diff is dirty', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(escalatingPreview() as never)
    renderWizardUpdate()

    expect(await screen.findByTestId('update-consent-escalations')).toHaveTextContent('hostNetwork')
    expect(stepLabels()).toEqual(['Consent', 'Deploy'])
    expect(screen.queryByTestId('update-clean-summary')).not.toBeInTheDocument()
  })

  it('fails CLOSED to the consent step when the preview request fails', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockRejectedValue(new Error('preview exploded'))
    renderWizardUpdate()

    expect(await screen.findByTestId('update-consent-diff-unavailable')).toBeInTheDocument()
    expect(stepLabels()).toEqual(['Consent', 'Deploy'])
    expect(screen.queryByTestId('update-clean-summary')).not.toBeInTheDocument()
  })

  it('does not treat an optional permission the operator declined earlier as new, and does not grant it', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(
      currentPermissions({
        permissions: [{ code: 'devices.read', requested: true, required: false, granted: false }],
      }) as never,
    )
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await screen.findByTestId('update-clean-summary')
    expect(screen.queryByTestId('update-consent-asks')).not.toBeInTheDocument()
    expect(stepLabels()).toEqual(['Deploy'])
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ grantedPermissions: [] })
  })

  it('lists a new optional permission unticked and grants it only when the operator ticks it', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(currentPermissions({ permissions: [] }) as never)
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    const row = await screen.findByTestId('perm-row-devices.read')
    expect(within(row).getByRole('checkbox')).not.toBeChecked()
    await userEvent.click(within(row).getByRole('checkbox'))
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await waitFor(() => expect(screen.getByTestId('wizard-next')).toBeEnabled())
    await userEvent.click(screen.getByTestId('wizard-next'))
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ grantedPermissions: ['devices.read'] })
  })

  it('leaves a new optional permission ungranted when the operator clicks through', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(currentPermissions({ permissions: [] }) as never)
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await screen.findByTestId('perm-row-devices.read')
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await waitFor(() => expect(screen.getByTestId('wizard-next')).toBeEnabled())
    await userEvent.click(screen.getByTestId('wizard-next'))
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ grantedPermissions: [] })
  })

  it('keeps a required permission that is not granted as a locked ask the update grants', async () => {
    const requiredManifest = JSON.stringify({
      ...(JSON.parse(deploymentManifestJson) as Record<string, unknown>),
      permissions: [{ code: 'devices.read', required: true }],
    })
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(
      currentPermissions({
        permissions: [{ code: 'devices.read', requested: true, required: true, granted: false }],
      }) as never,
    )
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate(requiredManifest)

    const row = await screen.findByTestId('perm-row-devices.read')
    expect(within(row).getByRole('checkbox')).toBeChecked()
    expect(within(row).getByRole('checkbox')).toBeDisabled()
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await waitFor(() => expect(screen.getByTestId('wizard-next')).toBeEnabled())
    await userEvent.click(screen.getByTestId('wizard-next'))
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ grantedPermissions: ['devices.read'] })
  })

  it('keeps the grants the operator holds when the update asks for nothing new', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await screen.findByTestId('update-clean-summary')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ grantedPermissions: ['devices.read'] })
  })

  it('honours the allHostsGranted sentinel instead of re-prompting for "*"', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(
      currentPermissions({ hostsRequested: ['*'], hostsGranted: [], allHostsGranted: true }) as never,
    )
    renderWizardUpdate(deploymentManifestWithAnyHostJson)

    expect(await screen.findByTestId('update-clean-summary')).toBeInTheDocument()
    expect(stepLabels()).toEqual(['Deploy'])
  })

  it('never shows the Provider step in update mode', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(escalatingPreview() as never)
    renderWizardUpdate()

    await screen.findByTestId('update-consent-diff')
    expect(stepLabels()).not.toContain('Provider')
    expect(screen.queryByTestId('provider-card-kubernetes')).not.toBeInTheDocument()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = screen.getByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    expect(await screen.findByTestId('workload-deploy-button')).toBeInTheDocument()
    expect(screen.queryByTestId('provider-card-kubernetes')).not.toBeInTheDocument()
  })

  it('keeps Deploy unreachable until the current parameters load', async () => {
    vi.spyOn(apiClient.workloads, 'list').mockImplementation(() => new Promise(() => {}) as never)
    renderWizardUpdate()

    expect(await screen.findByTestId('update-params-loading')).toBeInTheDocument()
    expect(screen.queryByTestId('workload-deploy-button')).not.toBeInTheDocument()
  })

  it('blocks Deploy with a retryable error when the current parameters FAIL to load', async () => {
    vi.spyOn(apiClient.workloads, 'list').mockRejectedValue(new Error('workloads exploded'))
    renderWizardUpdate()

    expect(await screen.findByTestId('update-params-error')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
    expect(screen.queryByTestId('workload-deploy-button')).not.toBeInTheDocument()
  })

  it('gates PREREQUISITES on the current parameters when the update only adds a workload', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(addedWorkloadPreview() as never)
    vi.spyOn(apiClient.workloads, 'list').mockRejectedValue(new Error('workloads exploded'))
    renderWizardUpdate()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = await screen.findByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    expect(stepLabels()).toEqual(['Consent', 'Prerequisites', 'Deploy'])
    expect(await screen.findByTestId('update-params-error')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Re-run preflight' })).not.toBeInTheDocument()
    expect(screen.queryByTestId('preflight-parameters-note')).not.toBeInTheDocument()
  })

  it('reaches Deploy from Prerequisites on an added-workload update — no Provider step to go back to', async () => {
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(addedWorkloadPreview() as never)
    renderWizardUpdate()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = await screen.findByTestId('wizard-next')
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    expect(stepLabels()).toEqual(['Consent', 'Prerequisites', 'Deploy'])
    expect(await screen.findByTestId('preflight-parameters-note')).toBeInTheDocument()
    expect(screen.queryByText(/Pick a provider first/)).not.toBeInTheDocument()

    const nextFromPrereqs = screen.getByTestId('wizard-next')
    await waitFor(() => expect(nextFromPrereqs).toBeEnabled())
    await userEvent.click(nextFromPrereqs)
    expect(await screen.findByTestId('workload-deploy-button')).toBeInTheDocument()
  })

  it('still shows all five steps and the Provider step for a FRESH install', async () => {
    const preview = vi.spyOn(apiClient.workloads.updates, 'preview')
    const permissions = vi.spyOn(apiClient.pluginPermissions, 'get')
    const workloads = vi.spyOn(apiClient.workloads, 'list')
    wrap(
      <PluginInstallDialog
        open
        seedKey={WIZARD_REPO_ID}
        repositoryId={WIZARD_REPO_ID}
        version="1.0.0"
        manifestJson={deploymentManifestJson}
        target={{ kind: 'install' }}
        onClose={() => {}}
      />,
    )

    await screen.findByTestId('consent-ack')
    expect(stepLabels()).toEqual(['Consent', 'Provider', 'Parameters', 'Prerequisites', 'Deploy'])
    expect(screen.getByLabelText('plugin instance display name')).toBeInTheDocument()
    expect(preview).not.toHaveBeenCalled()
    expect(permissions).not.toHaveBeenCalled()
    expect(workloads).not.toHaveBeenCalled()
  })
})

describe('a clean update does not re-ask for privileges already approved', () => {
  beforeEach(stubPrivilegedFinalConsent)

  it('shows neither the privilege wall nor a second acknowledgement', async () => {
    renderWizardUpdate()

    const deploy = await screen.findByTestId('workload-deploy-button')
    expect(screen.getByTestId('update-clean-summary')).toBeInTheDocument()
    expect(screen.queryByTestId('deploy-consent-recheck')).not.toBeInTheDocument()
    expect(screen.queryByTestId('deploy-consent-ack')).not.toBeInTheDocument()
    await waitFor(() => expect(deploy).toBeEnabled())
  })

  it('installs on one click, carrying the acknowledgement recorded at install time', async () => {
    const install = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ workloadConsentAcknowledged: true })
  })

  it('keeps the list readable on demand', async () => {
    renderWizardUpdate()

    await screen.findByTestId('workload-deploy-button')
    await userEvent.click(await screen.findByTestId('deploy-consent-review-toggle'))

    expect(await screen.findByTestId('privilege-runAsRoot')).toHaveAttribute('data-severity', 'danger')
    expect(screen.queryByTestId('deploy-consent-ack')).not.toBeInTheDocument()
  })

  it('re-asks in full once the operator CHANGES the network posture from the update itself', async () => {
    renderWizardUpdate(deploymentManifestWithNetworkParamsJson)

    await screen.findByTestId('workload-deploy-button')
    await userEvent.click(screen.getByTestId('update-parameters-toggle'))

    const modeField = within(await screen.findByTestId('param-field-network.mode')).getByRole('textbox')
    await userEvent.clear(modeField)
    await userEvent.type(modeField, 'operatorNetwork')

    expect(await screen.findByTestId('deploy-consent-recheck')).toBeInTheDocument()
    expect(screen.getByTestId('deploy-consent-ack')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeDisabled())
  })
})
