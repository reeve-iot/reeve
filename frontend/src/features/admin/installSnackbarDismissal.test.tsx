import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { PluginInstallDialog } from './PluginInstallDialog'
import { WorkloadInstallWizard } from './WorkloadInstallWizard'
import {
  WIZARD_PLUGIN_INSTANCE_ID,
  WIZARD_REPO_ID,
  deploymentManifestJson,
  driveToDeploy,
  installResponse,
  stubWizardEndpoints,
} from './__testutils__/wizard'

const REPO_ID = '22222222-2222-2222-2222-222222222222'
const INSTANCE_ID = '33333333-3333-3333-3333-333333333333'
const HOST_UPGRADE = 'Manifest requires backend >= 2.39.0; running host is 2.37.1.'
const wizardManifest = JSON.parse(deploymentManifestJson) as PluginManifest

const NO_PARAMS_MANIFEST = JSON.stringify({
  pluginTypeId: 'midea-ac',
  version: '1.0.1',
  displayName: 'Midea Air Conditioner',
  permissions: [{ code: 'storage', required: true }],
})

const WITH_PARAMS_MANIFEST = JSON.stringify({
  pluginTypeId: 'midea-ac',
  version: '1.0.1',
  displayName: 'Midea Air Conditioner',
  permissions: [{ code: 'storage', required: true }],
  configSchema: [{ name: 'DeviceIp', label: 'Device IP', type: 'text', required: true }],
})

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

function stubInstall(extra: Record<string, unknown> = {}): void {
  server.use(
    http.post(`/api/plugins/repositories/${REPO_ID}/install`, () =>
      HttpResponse.json({ pluginTypeId: 'midea-ac', version: '1.0.1', assemblyPath: 'x', ...extra }),
    ),
  )
}

function renderDialog(manifestJson: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <PluginInstallDialog
          open
          seedKey="midea-1.0.1"
          repositoryId={REPO_ID}
          version="1.0.1"
          manifestJson={manifestJson}
          target={{ kind: 'install' }}
          onClose={() => {}}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

function renderWizard() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <WorkloadInstallWizard
          open
          seedKey="install-acme-1.0.0"
          repositoryId={WIZARD_REPO_ID}
          version="1.0.0"
          manifestJson={deploymentManifestJson}
          manifest={wizardManifest}
          target={{ kind: 'install' }}
          onClose={() => {}}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

async function deploy(installOverrides: Record<string, unknown> = {}): Promise<void> {
  vi.spyOn(apiClient.pluginRepositories, 'install')
    .mockResolvedValue(installResponse(installOverrides) as never)
  vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({ instances: [], pluginHealth: [] } as never)
  renderWizard()
  await driveToDeploy()
  await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
  await userEvent.click(screen.getByTestId('workload-deploy-button'))
}

function somethingUnrelated(): HTMLElement {
  return screen.getByText('Install plugin from release')
}

async function clickThenLetAnyExitTransitionFinish(target: HTMLElement): Promise<void> {
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'], shouldAdvanceTime: true })
  try {
    await setupUser().click(target)
    await act(() => vi.advanceTimersByTimeAsync(500))
  } finally {
    vi.useRealTimers()
  }
}

interface InstallSurface {
  name: string
  notCreatedTestId: string
  arrange(): void
  install(response: Record<string, unknown>, createInstance: 'created' | 'rejected'): Promise<void>
}

const surfaces: InstallSurface[] = [
  {
    name: 'single-stage install dialog',
    notCreatedTestId: 'install-instance-not-created-snackbar',
    arrange() {
      useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
    },
    async install(response, createInstance) {
      stubInstall(response)
      const spy = vi.spyOn(apiClient.plugins, 'createInstance')
      if (createInstance === 'created') spy.mockResolvedValue(buildPluginInstance({ id: INSTANCE_ID }))
      else spy.mockRejectedValue(new Error('DeviceIp is required.'))
      renderDialog(WITH_PARAMS_MANIFEST)

      await userEvent.type(screen.getByRole('textbox', { name: /Device IP/ }), '10.0.0.5')
      await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
      await userEvent.click(screen.getByTestId('install-submit'))
    },
  },
  {
    name: 'workload install wizard',
    notCreatedTestId: 'wizard-install-instance-not-created-snackbar',
    arrange() {
      useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
      stubWizardEndpoints()
    },
    async install(response, createInstance) {
      const spy = vi.spyOn(apiClient.plugins, 'createInstance')
      if (createInstance === 'created') spy.mockResolvedValue(buildPluginInstance({ id: WIZARD_PLUGIN_INSTANCE_ID }))
      else spy.mockRejectedValue(new Error('The server rejected it.'))
      await deploy(response)
    },
  },
]

describe.each(surfaces)('$name — a warning survives a stray click', (surface) => {
  beforeEach(() => surface.arrange())

  it('keeps the host-upgrade error up', async () => {
    await surface.install({ hostUpgradeReason: HOST_UPGRADE, artifactRejectedReason: null }, 'created')
    await screen.findByTestId('install-host-upgrade-snackbar')

    await clickThenLetAnyExitTransitionFinish(somethingUnrelated())
    expect(screen.getByTestId('install-host-upgrade-snackbar')).toBeInTheDocument()
  })

  it('shows the rejection instead of the restart snackbar', async () => {
    await surface.install({ artifactRejectedReason: 'echo_mismatch', requiresRestart: true }, 'created')

    const rejected = await screen.findByTestId('install-artifact-rejected-snackbar')
    expect(rejected).toHaveTextContent('echo_mismatch')
    expect(rejected).toHaveTextContent(/install a different version, or remove the conflict it names/i)
    expect(screen.queryByTestId('install-requires-restart-snackbar')).not.toBeInTheDocument()
  })

  it('keeps the instance-not-created warning up', async () => {
    await surface.install({}, 'rejected')
    await screen.findByTestId(surface.notCreatedTestId)

    await clickThenLetAnyExitTransitionFinish(somethingUnrelated())
    expect(screen.getByTestId(surface.notCreatedTestId)).toBeInTheDocument()
  })

  it('still closes the host-upgrade error on its own close button', async () => {
    await surface.install({ hostUpgradeReason: HOST_UPGRADE, artifactRejectedReason: null }, 'created')
    const snackbar = await screen.findByTestId('install-host-upgrade-snackbar')

    await clickThenLetAnyExitTransitionFinish(within(snackbar).getByTitle('Close'))
    expect(screen.queryByTestId('install-host-upgrade-snackbar')).not.toBeInTheDocument()
  })
})

describe('single-stage install dialog — the add-an-instance call-to-action', () => {
  beforeEach(() => {
    useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
  })

  it('keeps the add-an-instance call-to-action up', async () => {
    stubInstall()
    renderDialog(NO_PARAMS_MANIFEST)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await screen.findByTestId('install-configure-instance-snackbar')

    await clickThenLetAnyExitTransitionFinish(somethingUnrelated())
    expect(screen.getByTestId('install-configure-instance-snackbar')).toBeInTheDocument()
  })

  it.each([
    ['an update to another version', '1.1.0'],
    ['an uninstall', null],
  ])('retires the call-to-action once the installed plugin moves on: %s', async (_case, laterVersion) => {
    stubInstall()
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    const dialog = (installedVersion: string | null) => (
      <AppThemeProvider>
        <QueryClientProvider client={qc}>
          <PluginInstallDialog
            open
            seedKey="midea-1.0.1"
            repositoryId={REPO_ID}
            version="1.0.1"
            manifestJson={NO_PARAMS_MANIFEST}
            installedVersion={installedVersion}
            target={{ kind: 'install' }}
            onClose={() => {}}
          />
        </QueryClientProvider>
      </AppThemeProvider>
    )
    const { rerender } = render(dialog(null))

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))
    await screen.findByTestId('install-configure-instance-snackbar')
    rerender(dialog('1.0.1'))
    expect(screen.getByTestId('install-configure-instance-snackbar')).toBeInTheDocument()

    rerender(dialog(laterVersion))

    await waitFor(() => expect(screen.queryByTestId('install-configure-instance-snackbar')).not.toBeInTheDocument())
  })
})
