import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { useAuthStore } from '../auth/authStore'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import type { PluginInstanceResponse } from '../../contracts/generated/plugins'
import {
  buildWorkloadInstallRequest,
  networkChoiceInvalidatesConsent,
  readNetworkConsentChoice,
  type WorkloadInstallRequestInputs,
  type WorkloadWizardState,
} from '../workloads/wizard/wizardTypes'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'
import {
  WIZARD_REPO_ID,
  installResponse,
  stubWizardEndpoints,
} from './__testutils__/wizard'

const SEED = 'install-acme-1.0.0'

const manifest: PluginManifest = {
  pluginTypeId: 'acme/coordinator',
  version: '1.0.0',
  displayName: 'Acme Coordinator',
  sha256: 'deadbeefcafe',
  permissions: ['devices.read'],
  deployment: {
    schemaVersion: 1,
    workloads: [
      {
        id: 'coordinator',
        displayName: 'Coordinator',
        parameters: [
          { name: 'network.mode', type: 'text', displayName: 'Network mode', default: 'cluster' },
          { name: 'network.attachments', type: 'text', displayName: 'Attachments', default: '' },
          { name: 'logLevel', type: 'text', displayName: 'Log level', default: 'info' },
        ],
      },
    ],
  },
}

function baseState(overrides: Partial<WorkloadWizardState> = {}): WorkloadWizardState {
  return {
    deploymentConsentAcknowledged: true,
    provider: 'docker',
    parameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan' },
    retainedRestore: {},
    ...overrides,
  }
}

function baseInputs(overrides: Partial<WorkloadInstallRequestInputs> = {}): WorkloadInstallRequestInputs {
  return {
    version: '1.0.0',
    identity: { displayName: 'Acme Coordinator', isEnabled: false, includeConfig: false },
    config: {},
    grantedPermissions: ['devices.read'],
    grantedDeviceTypes: [],
    grantedHosts: [],
    consentInherited: false,
    state: baseState(),
    ...overrides,
  }
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  stubWizardEndpoints()
})

const manifestWithConfig: PluginManifest = {
  ...manifest,
  configSchema: [{ name: 'DeviceIp', label: 'Device IP', type: 'text', required: true }],
}

interface WizardProps {
  open?: boolean
  seedKey?: string
  manifest?: PluginManifest
  instance?: { pluginInstanceId: string; displayName: string }
  currentVersion?: string
  version?: string
}

function wizardElement(props: WizardProps = {}) {
  const { open = true, seedKey = SEED, manifest: m = manifest, version = '1.0.0' } = props
  return (
    <WorkloadInstallWizard
      open={open}
      seedKey={seedKey}
      repositoryId={WIZARD_REPO_ID}
      version={version}
      manifestJson={JSON.stringify(m)}
      manifest={m}
      target={
        props.instance
          ? { kind: 'changeVersion', instance: { ...props.instance, isEnabled: false, currentVersion: props.currentVersion ?? null } }
          : { kind: 'install' }
      }
      currentVersion={props.currentVersion}
      onClose={() => {}}
    />
  )
}

function renderWizard(props: WizardProps = {}) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  const wrap = (p: WizardProps) => (
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{wizardElement(p)}</QueryClientProvider>
    </AppThemeProvider>
  )
  const view = render(wrap(props))
  return { ...view, setProps: (next: WizardProps) => view.rerender(wrap(next)) }
}

function deferred<T>(): { promise: Promise<T>; resolve: (value: T) => void } {
  let resolve!: (value: T) => void
  const promise = new Promise<T>((res) => {
    resolve = res
  })
  return { promise, resolve }
}

function consentCheckbox(): HTMLElement {
  return within(screen.getByTestId('consent-ack')).getByRole('checkbox')
}

async function clickNext(): Promise<void> {
  const next = screen.getByTestId('wizard-next') as HTMLButtonElement
  await waitFor(() => expect(next).toBeEnabled())
  await userEvent.click(next)
}

async function clickBack(): Promise<void> {
  await userEvent.click(screen.getByTestId('wizard-back'))
}

function snackbarAnchor(alert: HTMLElement): string {
  const root = alert.closest('.MuiSnackbar-root')
  const token = [...(root?.classList ?? [])].find((c) => c.startsWith('MuiSnackbar-anchorOrigin'))
  if (!token) throw new Error('the alert has no MUI snackbar root carrying an anchor class')
  return token
}

describe('the install request body', () => {
  it('carries the granted set, the consent acknowledgement and the deployment parameters', () => {
    const body = buildWorkloadInstallRequest(baseInputs())
    expect(body).toEqual({
      version: '1.0.0',
      displayName: 'Acme Coordinator',
      isEnabled: false,
      grantedPermissions: ['devices.read'],
      grantedDeviceTypes: [],
      grantedHosts: [],
      workloadConsentAcknowledged: true,
      deploymentParameters: { 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan' },
    })
  })

  it('posts the acknowledgement and parameters on the REAL captured install request', async () => {
    const install = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    renderWizard()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    await clickNext()
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    const body = install.mock.calls[0][1] as Record<string, unknown>
    expect(body.workloadConsentAcknowledged).toBe(true)
  })
})

describe('a network change invalidates the step-1 consent acknowledgement', () => {
  it('clears the acknowledgement when network.mode changes afterwards', async () => {
    renderWizard()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    expect(consentCheckbox()).toBeChecked()
    await clickNext()
    await clickNext()

    const modeField = within(await screen.findByTestId('param-field-network.mode')).getByRole('textbox')
    await userEvent.clear(modeField)
    await userEvent.type(modeField, 'operatorNetwork')

    await clickBack()
    await clickBack()

    await waitFor(() => expect(consentCheckbox()).not.toBeChecked())
    expect(screen.getByTestId('wizard-next')).toBeDisabled()
  })

  it('clears the acknowledgement when the ATTACHMENT SET changes afterwards', async () => {
    renderWizard()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()

    const attachmentsField = within(await screen.findByTestId('param-field-network.attachments')).getByRole('textbox')
    await userEvent.type(attachmentsField, 'iot-macvlan')

    await clickBack()
    await clickBack()

    await waitFor(() => expect(consentCheckbox()).not.toBeChecked())
  })

  it('does NOT clear the acknowledgement when an unrelated parameter changes', async () => {
    renderWizard()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()

    const unrelated = within(await screen.findByTestId('param-field-logLevel')).getByRole('textbox')
    await userEvent.clear(unrelated)
    await userEvent.type(unrelated, 'debug')

    await clickBack()
    await clickBack()

    expect(consentCheckbox()).toBeChecked()
    await waitFor(() => expect(screen.getByTestId('wizard-next')).toBeEnabled())
  })

  it('treats the Parameters step SEEDING a default as no change (absent → seeded)', () => {
    const beforeSeed = readNetworkConsentChoice({})
    const afterSeed = readNetworkConsentChoice({ 'network.mode': 'cluster', 'network.attachments': '' })
    expect(networkChoiceInvalidatesConsent(beforeSeed, afterSeed)).toBe(false)

    expect(
      networkChoiceInvalidatesConsent(
        afterSeed,
        readNetworkConsentChoice({ 'network.mode': 'operatorNetwork', 'network.attachments': '' }),
      ),
    ).toBe(true)
    expect(
      networkChoiceInvalidatesConsent(
        afterSeed,
        readNetworkConsentChoice({ 'network.mode': 'cluster', 'network.attachments': 'iot-macvlan' }),
      ),
    ).toBe(true)

    expect(
      networkChoiceInvalidatesConsent(
        readNetworkConsentChoice({ 'network.mode': 'operatorNetwork', 'network.attachments': 'iot-macvlan' }),
        readNetworkConsentChoice({ 'network.mode': 'operatorNetwork' }),
      ),
    ).toBe(true)

    expect(
      networkChoiceInvalidatesConsent(
        readNetworkConsentChoice({ 'network.mode': 'cluster', logLevel: 'info' }),
        readNetworkConsentChoice({ 'network.mode': 'cluster', logLevel: 'debug' }),
      ),
    ).toBe(false)
  })
})

describe('buildWorkloadInstallRequest — the resource-adoption decision', () => {
  it('omits the field entirely when the operator adopted nothing', () => {
    const body = buildWorkloadInstallRequest(baseInputs({ adoptDeclaredResourceWorkloadIds: [] }))

    expect(body).not.toHaveProperty('adoptDeclaredResourceWorkloadIds')
  })

  it('omits it when the caller passes nothing at all', () => {
    expect(buildWorkloadInstallRequest(baseInputs())).not.toHaveProperty('adoptDeclaredResourceWorkloadIds')
  })

  it('carries exactly the checked workload ids, and no axis list', () => {
    const body = buildWorkloadInstallRequest(
      baseInputs({ adoptDeclaredResourceWorkloadIds: ['zigbee2mqtt'] }),
    )

    expect(body.adoptDeclaredResourceWorkloadIds).toEqual(['zigbee2mqtt'])
    expect(JSON.stringify(body)).not.toContain('resources.limits')
  })
})

describe('WorkloadInstallWizard — a fresh install creates its own instance', () => {
  const CREATED_INSTANCE_ID = '99999999-9999-4999-8999-999999999999'

  async function driveAndDeploy(): Promise<void> {
    renderWizard()
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    await clickNext()
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
  }

  it('creates the instance with the identity the wizard collected', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    const createInstance = vi
      .spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    renderWizard({ manifest: manifestWithConfig })
    await userEvent.type(await screen.findByLabelText('plugin instance display name'), 'Bedroom Coordinator')
    expect(screen.getByLabelText('enable plugin after install')).toBeChecked()
    await userEvent.click(screen.getByLabelText('enable plugin after install'))
    await userEvent.click(screen.getByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    const deviceIp = within(await screen.findByTestId('install-config-section')).getByRole('textbox', {
      name: /Device IP/,
    })
    await userEvent.type(deviceIp, '10.0.0.5')
    await clickNext()
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))
    expect(createInstance).toHaveBeenCalledWith({
      pluginTypeId: 'acme/coordinator',
      displayName: 'Bedroom Coordinator',
      isEnabled: false,
      config: { DeviceIp: '10.0.0.5' },
      deploymentParameters: { 'network.mode': 'cluster', 'network.attachments': '', logLevel: 'info' },
    })
  })

  it('creates the instance with the very parameter map the install was sent', async () => {
    const install = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    const createInstance = vi
      .spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    renderWizard()
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    const logLevel = within(await screen.findByTestId('workload-parameters-form')).getByRole('textbox', {
      name: /Log level/,
    })
    await userEvent.clear(logLevel)
    await userEvent.type(logLevel, 'trace')
    await clickNext()
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))
    const installed = install.mock.calls[0][1] as Record<string, unknown>
    expect(installed.deploymentParameters).toMatchObject({ logLevel: 'trace' })
    expect(createInstance.mock.calls[0][0].deploymentParameters).toEqual(installed.deploymentParameters)
  })

  it('streams workloads for the id the CREATE returned, and for no other', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    const list = vi
      .spyOn(apiClient.workloads, 'list')
      .mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    await driveAndDeploy()

    await waitFor(() => expect(list).toHaveBeenCalled())
    const streamedIds = list.mock.calls.map((call) => call[0])
    expect([...new Set(streamedIds)]).toEqual([CREATED_INSTANCE_ID])
  })

  it('stays busy from the deploy click until the create settles', async () => {
    const install = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    const create = deferred<PluginInstanceResponse>()
    const createInstance = vi
      .spyOn(apiClient.plugins, 'createInstance')
      .mockReturnValue(create.promise)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    await driveAndDeploy()
    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))

    expect(screen.queryByTestId('workload-deploy-button')).not.toBeInTheDocument()
    expect(screen.getByTestId('workload-deploy-pending')).toBeInTheDocument()
    expect(screen.getByTestId('wizard-back')).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Close' })).toBeDisabled()

    create.resolve(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    await screen.findByTestId('workload-deploy-status')
    expect(install).toHaveBeenCalledTimes(1)
  })

  it('clears the instance warning when the operator deploys again', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.plugins, 'createInstance')
      .mockRejectedValueOnce(new Error('The server rejected it.'))
      .mockResolvedValue(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    await driveAndDeploy()
    await screen.findByTestId('wizard-install-instance-not-created-snackbar')

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await screen.findByTestId('workload-deploy-status')
    await waitFor(() =>
      expect(screen.queryByTestId('wizard-install-instance-not-created-snackbar')).not.toBeInTheDocument(),
    )
  })

  it('drops a create that lands after the wizard moved to another target', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    const create = deferred<PluginInstanceResponse>()
    const createInstance = vi
      .spyOn(apiClient.plugins, 'createInstance')
      .mockReturnValue(create.promise)
    const list = vi
      .spyOn(apiClient.workloads, 'list')
      .mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    const view = renderWizard()
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    await clickNext()
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))

    view.setProps({ open: false })
    view.setProps({ seedKey: 'install-acme-2.0.0' })
    await act(async () => {
      create.resolve(buildPluginInstance({ id: CREATED_INSTANCE_ID }))
    })

    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await clickNext()
    await clickNext()
    await clickNext()
    expect(await screen.findByTestId('workload-deploy-button')).toBeInTheDocument()
    expect(screen.queryByTestId('workload-deploy-status')).not.toBeInTheDocument()
    expect(list).not.toHaveBeenCalled()
  })

  it('does not stack the restart warning under the instance warning', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse({ requiresRestart: true, artifactRejectedReason: null }) as never)
    vi.spyOn(apiClient.plugins, 'createInstance').mockRejectedValue(new Error('The server rejected it.'))

    await driveAndDeploy()

    const instanceWarning = await screen.findByTestId('wizard-install-instance-not-created-snackbar')
    const restartWarning = screen.getByTestId('install-requires-restart-snackbar')
    expect(snackbarAnchor(restartWarning)).not.toBe(snackbarAnchor(instanceWarning))
  })

  it('does not report the deploy as installed when the instance could not be created', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.plugins, 'createInstance').mockRejectedValue(new Error('The server rejected it.'))
    const list = vi
      .spyOn(apiClient.workloads, 'list')
      .mockResolvedValue({ instances: [], pluginHealth: [] } as never)

    await driveAndDeploy()

    const snackbar = await screen.findByTestId('wizard-install-instance-not-created-snackbar')
    expect(snackbar).toHaveTextContent(/instance was not created/i)
    expect(list).not.toHaveBeenCalled()
    expect(screen.queryByTestId('workload-deploy-status')).not.toBeInTheDocument()
  })
})

describe('WorkloadInstallWizard — update request target', () => {
  it('sends the selected instance id when submitting an update', async () => {
    const targetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockRejectedValueOnce(new ApiError('Confirmation required', 409, undefined, {
        reason: 'requires_confirmation', anomalies: [{ code: 'signing_key_changed', severity: 'warning' }],
      }))
      .mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue({
      ok: true,
      pluginInstanceId: targetId,
      fromVersion: '1.0.0',
      toVersion: '1.1.0',
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      changedWorkloadIds: [],
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      anyNewNetworkPosture: false,
      anyNewPrivilege: false,
      requiresApprove: false,
      informationalNotes: [],
      workloads: [],
      instances: [],
    } as never)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      repositoryId: WIZARD_REPO_ID, pluginTypeId: manifest.pluginTypeId, permissions: [],
      deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
      hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    })

    renderWizard({ instance: { pluginInstanceId: targetId, displayName: 'Newer' }, currentVersion: '1.0.0', version: '1.1.0' })
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(screen.getByTestId('anomaly-confirm')).toBeInTheDocument())
    expect(install.mock.calls[0]![1].instanceId).toBe(targetId)
    await userEvent.click(screen.getByLabelText('acknowledge-anomalies'))
    await userEvent.click(screen.getByTestId('anomaly-confirm'))
    await waitFor(() => expect(install).toHaveBeenCalledTimes(2))
    expect(install.mock.calls[1]![1].instanceId).toBe(targetId)
    expect(install.mock.calls[1]![1].acknowledgedAnomalies).toEqual(['signing_key_changed'])
  })
})

describe('WorkloadInstallWizard — permission defaults', () => {
  const targetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'
  const optionalManifest: PluginManifest = {
    ...manifest,
    version: '1.1.0',
    permissions: [
      { code: 'devices.read', required: false },
      { code: 'http.outbound', required: false },
      { code: 'cache', required: false },
    ],
  }

  function stubUpdate(): void {
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue({
      ok: true,
      pluginInstanceId: targetId,
      fromVersion: '1.0.0',
      toVersion: '1.1.0',
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      changedWorkloadIds: [],
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      requiresApprove: false,
      informationalNotes: [],
      workloads: [],
      instances: [],
    } as never)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      repositoryId: WIZARD_REPO_ID,
      pluginTypeId: manifest.pluginTypeId,
      permissions: [
        { code: 'devices.read', requested: true, required: false, granted: true },
        { code: 'http.outbound', requested: true, required: false, granted: false },
      ],
      deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
      hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    })
  }

  it('does not list an already declared, ungranted optional permission as new and leaves a truly new optional one unchecked', async () => {
    stubUpdate()
    renderWizard({
      manifest: optionalManifest,
      instance: { pluginInstanceId: targetId, displayName: 'Newer' },
      currentVersion: '1.0.0',
      version: '1.1.0',
    })

    const asks = await screen.findByTestId('update-consent-asks')
    expect(within(asks).queryByTestId('perm-row-http.outbound')).not.toBeInTheDocument()
    expect(within(asks).queryByTestId('perm-row-devices.read')).not.toBeInTheDocument()
    expect(within(asks).getByLabelText('permission cache')).not.toBeChecked()
  })

  it('leaves every optional permission unchecked on a fresh install', async () => {
    renderWizard({ manifest: optionalManifest })

    expect(await screen.findByLabelText('permission http.outbound')).not.toBeChecked()
    expect(screen.getByLabelText('permission cache')).not.toBeChecked()
  })
})

describe('WorkloadInstallWizard — the permission grant an update submits', () => {
  const targetId = 'dddddddd-dddd-4ddd-8ddd-dddddddddddd'

  function updateManifest(permissions: Array<{ code: string; required: boolean }>): PluginManifest {
    return { ...manifest, version: '1.1.0', permissions }
  }

  function stubUpdateEndpoints(): ReturnType<typeof vi.spyOn> {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue({
      ok: true,
      pluginInstanceId: targetId,
      fromVersion: '1.0.0',
      toVersion: '1.1.0',
      addedWorkloadIds: [],
      removedWorkloadIds: [],
      changedWorkloadIds: [],
      anyNewRequiredParameters: false,
      anyAddedWorkloadRequiresApproval: false,
      anySecurityEscalation: false,
      anyProtocolFloorRaised: false,
      anyProtocolUnparseable: false,
      requiresApprove: false,
      informationalNotes: [],
      workloads: [],
      instances: [],
    } as never)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      repositoryId: WIZARD_REPO_ID,
      pluginTypeId: manifest.pluginTypeId,
      permissions: [
        { code: 'devices.read', requested: true, required: false, granted: true },
        { code: 'http.outbound', requested: true, required: false, granted: false },
      ],
      deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
      hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    })
    return install
  }

  async function submitUpdate(
    permissions: Array<{ code: string; required: boolean }>,
    tick: string[] = [],
  ): Promise<string[]> {
    const install = stubUpdateEndpoints()
    renderWizard({
      manifest: updateManifest(permissions),
      instance: { pluginInstanceId: targetId, displayName: 'Newer' },
      currentVersion: '1.0.0',
      version: '1.1.0',
    })
    await screen.findByTestId('update-consent-asks')
    for (const code of tick) await userEvent.click(screen.getByLabelText(`permission ${code}`))
    await userEvent.click(await screen.findByTestId('consent-ack'))
    await clickNext()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
    await waitFor(() => expect(install).toHaveBeenCalledTimes(1))
    return (install.mock.calls[0]![1] as { grantedPermissions: string[] }).grantedPermissions
  }

  it('keeps an optional permission the operator granted earlier', async () => {
    const granted = await submitUpdate([
      { code: 'devices.read', required: false },
      { code: 'cache', required: false },
    ])
    expect(granted).toContain('devices.read')
  })

  it('includes a required permission', async () => {
    const granted = await submitUpdate([
      { code: 'devices.read', required: false },
      { code: 'secrets.read', required: true },
    ])
    expect(granted).toEqual(expect.arrayContaining(['devices.read', 'secrets.read']))
  })

  it('leaves a new optional ask out when the operator did not tick it', async () => {
    const granted = await submitUpdate([
      { code: 'devices.read', required: false },
      { code: 'cache', required: false },
    ])
    expect(granted).not.toContain('cache')
    expect(granted).not.toContain('http.outbound')
  })

  it('includes a new optional ask the operator ticked', async () => {
    const granted = await submitUpdate(
      [
        { code: 'devices.read', required: false },
        { code: 'cache', required: false },
      ],
      ['cache'],
    )
    expect(granted).toEqual(expect.arrayContaining(['devices.read', 'cache']))
  })
})
