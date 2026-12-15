import { cleanup, render, screen, waitFor } from '@testing-library/react'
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
  WIZARD_REPO_ID,
  deploymentManifestJson,
  driveToDeploy,
  emptyGrantResponse,
  installResponse,
  stubWizardEndpoints,
  unavailableUpdatePreview,
  workloadListResponse,
} from './__testutils__/wizard'

const REPO_ID = '11111111-1111-1111-1111-111111111111'
const INSTANCE_ID = '77777777-7777-7777-7777-777777777777'

const plainManifestJson = JSON.stringify({
  pluginTypeId: 'acme.foo',
  version: '1.1.0',
  displayName: 'Manifest Default Name',
  capabilities: [],
  configSchema: [{ name: 'endpoint', label: 'Endpoint', type: 'text', defaultValue: 'http://default' }],
})

const deploymentManifestWithConfigJson = JSON.stringify({
  ...(JSON.parse(deploymentManifestJson) as Record<string, unknown>),
  configSchema: [{ name: 'endpoint', label: 'Endpoint', type: 'text', defaultValue: 'http://default' }],
})

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyGrantResponse() as never)
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function renderUpdate() {
  return wrap(
    <PluginInstallDialog
      open
      seedKey={`update-${INSTANCE_ID}-1.1.0`}
      repositoryId={REPO_ID}
      version="1.1.0"
      manifestJson={plainManifestJson}
      title="Update to v1.1.0"
      target={{ kind: 'changeVersion', instance: { pluginInstanceId: INSTANCE_ID, displayName: 'My Foo', isEnabled: true, currentVersion: '1.0.0' } }}
      currentVersion="1.0.0"
      onClose={() => {}}
    />,
  )
}

describe('PluginInstallDialog — update mode (single-stage)', () => {
  it('hides the identity fields and states what is being updated', () => {
    renderUpdate()

    expect(screen.queryByLabelText('plugin instance display name')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('enable plugin after install')).not.toBeInTheDocument()
    expect(screen.getByText(/My Foo/)).toBeInTheDocument()
    expect(screen.getByText(/v1\.0\.0 → v1\.1\.0/)).toBeInTheDocument()
  })

  it('sends the EXISTING instance name, never the manifest default', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ displayName: 'My Foo', isEnabled: true })
  })

  it('omits config until the operator edits a field', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).not.toHaveProperty('config')
  })

  it('sends config once the operator edits a field', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await userEvent.clear(screen.getByLabelText(/Endpoint/))
    await userEvent.type(screen.getByLabelText(/Endpoint/), 'http://edited')
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1].config).toMatchObject({ endpoint: 'http://edited' })
  })

  it('anUpdateShowsThePoolReadOnly', async () => {
    server.use(http.get('/api/plugins/types', () => HttpResponse.json([
      { pluginTypeId: 'acme.foo', displayName: 'Foo', description: '', category: 'x', instanceCount: 1, isLoaded: true, loadError: null, configurationSchema: [], poolId: 'garage', runsInPool: true },
    ])))
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    const readOnly = await screen.findByTestId('pool-picker-readonly')
    expect(readOnly).toHaveTextContent('Runs in the pool garage')
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).not.toHaveProperty('poolId')
  })

  it('anUpdateOfATypeThatIsNotAssignedAsksForThePool', async () => {
    server.use(http.get('/api/plugins/types', () => HttpResponse.json([
      { pluginTypeId: 'acme.foo', displayName: 'Foo', description: '', category: 'x', instanceCount: 1, isLoaded: true, loadError: null, configurationSchema: [], poolId: null, runsInPool: true },
    ])))
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await screen.findByTestId('pool-picker')
    expect(screen.queryByTestId('pool-picker-readonly')).not.toBeInTheDocument()
    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ poolId: 'default' })
  })

  it('anUpdateOfATypeMissingFromTheTypeListShowsNoPickerAndSendsNoPool', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-picker-readonly')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).not.toHaveProperty('poolId')
  })

  it('anUpdateOfATypeThatDoesNotRunInAPoolShowsNoPickerAndSendsNoPool', async () => {
    server.use(http.get('/api/plugins/types', () => HttpResponse.json([
      { pluginTypeId: 'acme.foo', displayName: 'Foo', description: '', category: 'x', instanceCount: 1, isLoaded: true, loadError: null, configurationSchema: [], poolId: null, runsInPool: false },
    ])))
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate()

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).not.toHaveProperty('poolId')
  })

  it('keeps the identity fields for a FRESH install', () => {
    wrap(
      <PluginInstallDialog
        open
        seedKey={REPO_ID}
        repositoryId={REPO_ID}
        version="1.1.0"
        manifestJson={plainManifestJson}
        target={{ kind: 'install' }}
        onClose={() => {}}
      />,
    )

    expect(screen.getByLabelText('plugin instance display name')).toBeInTheDocument()
    expect(screen.getByLabelText('enable plugin after install')).toBeInTheDocument()
  })

  it('still sends the manifest default name and the seeded config for a FRESH install', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, pluginTypeId: 'acme.foo', artifactRejectedReason: null } as never)
    const createInstance = vi.spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue({ id: INSTANCE_ID } as never)
    wrap(
      <PluginInstallDialog
        open
        seedKey={REPO_ID}
        repositoryId={REPO_ID}
        version="1.1.0"
        manifestJson={plainManifestJson}
        target={{ kind: 'install' }}
        onClose={() => {}}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({
      displayName: 'Manifest Default Name',
      isEnabled: false,
      config: { endpoint: 'http://default' },
    })
    await waitFor(() => expect(createInstance).toHaveBeenCalledTimes(1))
    expect(createInstance).toHaveBeenCalledWith({
      pluginTypeId: 'acme.foo',
      displayName: 'Manifest Default Name',
      isEnabled: false,
      config: { endpoint: 'http://default' },
    })
  })
})

function renderWizardUpdate() {
  return wrap(
    <PluginInstallDialog
      open
      seedKey={`update-${WIZARD_PLUGIN_INSTANCE_ID}-1.0.0`}
      repositoryId={WIZARD_REPO_ID}
      version="1.0.0"
      manifestJson={deploymentManifestWithConfigJson}
      title="Update to v1.0.0"
      target={{ kind: 'changeVersion', instance: { pluginInstanceId: WIZARD_PLUGIN_INSTANCE_ID, displayName: 'My Coordinator', isEnabled: true, currentVersion: '0.9.0' } }}
      currentVersion="0.9.0"
      onClose={() => {}}
    />,
  )
}

describe('PluginInstallDialog — update mode (deployment wizard)', () => {
  beforeEach(() => {
    stubWizardEndpoints()
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(unavailableUpdatePreview() as never)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyGrantResponse() as never)
  })

  it('replaces the Consent step identity fields with the update header', async () => {
    renderWizardUpdate()

    expect(await screen.findByTestId('update-identity-header')).toBeInTheDocument()
    expect(screen.queryByLabelText('plugin instance display name')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('enable plugin after install')).not.toBeInTheDocument()
    expect(screen.getByText(/My Coordinator/)).toBeInTheDocument()
    expect(screen.getByText(/v0\.9\.0 → v1\.0\.0/)).toBeInTheDocument()
  })

  it('assembles the install request with the EXISTING instance name and omits config', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1]).toMatchObject({ displayName: 'My Coordinator', isEnabled: true })
    expect(install.mock.calls[0][1]).not.toHaveProperty('config')
  })

  it('sends config once the operator edits a field behind the Deploy step disclosure', async () => {
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    renderWizardUpdate()

    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = screen.getByTestId('wizard-next') as HTMLButtonElement
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    await userEvent.click(await screen.findByTestId('update-parameters-toggle'))
    const endpoint = await screen.findByLabelText(/Endpoint/)
    await userEvent.clear(endpoint)
    await userEvent.type(endpoint, 'http://edited')

    await screen.findByTestId('workload-deploy-button')
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(install).toHaveBeenCalled())
    expect(install.mock.calls[0][1].config).toMatchObject({ endpoint: 'http://edited' })
  })

  it('creates NO instance — an update targets the one that already exists', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponse() as never)
    const createInstance = vi.spyOn(apiClient.plugins, 'createInstance')
    renderWizardUpdate()

    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    expect(await screen.findByTestId('workload-deploy-status')).toBeInTheDocument()
    expect(createInstance).not.toHaveBeenCalled()
  })

  it('keeps the Consent step identity fields for a FRESH deployment install', async () => {
    wrap(
      <PluginInstallDialog
        open
        seedKey={WIZARD_REPO_ID}
        repositoryId={WIZARD_REPO_ID}
        version="1.0.0"
        manifestJson={deploymentManifestWithConfigJson}
        target={{ kind: 'install' }}
        onClose={() => {}}
      />,
    )

    expect(await screen.findByLabelText('plugin instance display name')).toBeInTheDocument()
    expect(screen.getByLabelText('enable plugin after install')).toBeInTheDocument()
    expect(screen.queryByTestId('update-identity-header')).not.toBeInTheDocument()
  })
})
