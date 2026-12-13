import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { PluginVersionsSection } from './PluginVersionsSection'
import {
  WIZARD_PLUGIN_INSTANCE_ID,
  WIZARD_REPO_ID,
  deploymentRelease,
  driveToDeploy,
  emptyGrantResponse,
  installResponse,
  stubWizardEndpoints,
  unavailableUpdatePreview,
  workloadListResponse,
} from './__testutils__/wizard'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('PluginVersionsSection — deployment install keeps the wizard open on success', () => {
  it('stays on the Deploy step streaming workload status after a successful install (does NOT close)', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([deploymentRelease()])
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse() as never)
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
    stubWizardEndpoints()

    const onInstalled = vi.fn()
    wrap(
      <PluginVersionsSection
        repositoryId={WIZARD_REPO_ID}
        currentVersion={null}
        installedInstanceId={null}
        installedInstanceName={null}
        installedInstanceEnabled={false}
        latestVersion="1.0.0"
        canManage
        onInstalled={onInstalled}
      />,
    )

    await userEvent.click(await screen.findByTestId('version-action-1.0.0'))
    expect(await screen.findByRole('dialog', { name: /Install version 1\.0\.0/i })).toBeInTheDocument()

    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    await waitFor(() => expect(onInstalled).toHaveBeenCalledTimes(1))

    expect(await screen.findByTestId('workload-deploy-status')).toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: /Install version 1\.0\.0/i })).toBeInTheDocument()
  })
})

describe('PluginVersionsSection — versions-table install of an INSTALLED plugin prefills its running config', () => {
  it('fetches the live instance config and gates the Parameters step (never blanks it) when installedInstanceId is set', async () => {
    const release = deploymentRelease({ id: 'rel-2', version: '2.0.0' })
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([release])
    stubWizardEndpoints()

    vi.spyOn(apiClient.workloads.updates, 'preview').mockResolvedValue(unavailableUpdatePreview() as never)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyGrantResponse() as never)

    let resolveList: (v: unknown) => void = () => {}
    const listSpy = vi
      .spyOn(apiClient.workloads, 'list')
      .mockImplementation(() => new Promise((res) => (resolveList = res)) as never)

    wrap(
      <PluginVersionsSection
        repositoryId={WIZARD_REPO_ID}
        currentVersion="1.0.0"
        installedInstanceId={WIZARD_PLUGIN_INSTANCE_ID}
        installedInstanceName="Kitchen deployment"
        installedInstanceEnabled
        latestVersion="2.0.0"
        canManage
        onInstalled={vi.fn()}
      />,
    )

    await userEvent.click(await screen.findByTestId('version-action-2.0.0'))
    expect(await screen.findByRole('dialog', { name: /Install version 2\.0\.0/i })).toBeInTheDocument()

    await waitFor(() =>
      expect(listSpy).toHaveBeenCalledWith(WIZARD_PLUGIN_INSTANCE_ID, expect.anything()),
    )

    await userEvent.click(await screen.findByTestId('consent-ack'))
    const next = screen.getByTestId('wizard-next') as HTMLButtonElement
    await waitFor(() => expect(next).toBeEnabled())
    await userEvent.click(next)

    expect(await screen.findByTestId('update-params-loading')).toBeInTheDocument()
    expect(screen.queryByTestId('workload-deploy-button')).not.toBeInTheDocument()

    resolveList(workloadListResponse())
    await waitFor(() =>
      expect(screen.queryByTestId('update-params-loading')).not.toBeInTheDocument(),
    )
  })
})

describe('PluginVersionsSection — a version change against an installed type mints no instance', () => {
  it('rolls a deployment-bearing plugin back with zero instances without creating one', async () => {
    const older = deploymentRelease({ id: 'rel-0', version: '0.9.0' })
    vi.spyOn(apiClient.pluginRepositories, 'listReleases').mockResolvedValue([older])
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue(installResponse({ version: '0.9.0' }) as never)
    const createSpy = vi.spyOn(apiClient.plugins, 'createInstance')
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue(workloadListResponse() as never)
    stubWizardEndpoints()

    wrap(
      <PluginVersionsSection
        repositoryId={WIZARD_REPO_ID}
        currentVersion="1.0.0"
        installedInstanceId={null}
        installedInstanceName={null}
        installedInstanceEnabled={false}
        latestVersion="1.0.0"
        canManage
        onInstalled={vi.fn()}
      />,
    )

    expect(await screen.findByTestId('version-action-0.9.0')).toHaveTextContent('Roll back')
    await userEvent.click(screen.getByTestId('version-action-0.9.0'))

    await screen.findByTestId('consent-ack')
    expect(screen.queryByLabelText('plugin instance display name')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('enable plugin after install')).not.toBeInTheDocument()

    await driveToDeploy()
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
    expect(createSpy).not.toHaveBeenCalled()
  })
})
