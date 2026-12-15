import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { PluginInstallDialog } from './PluginInstallDialog'

const REPO_ID = '11111111-1111-1111-1111-111111111111'
const INSTANCE_ID = '77777777-7777-7777-7777-777777777777'

const plainManifestJson = JSON.stringify({
  pluginTypeId: 'acme.foo',
  version: '1.1.0',
  displayName: 'Manifest Default Name',
  capabilities: [],
  configSchema: [{ name: 'endpoint', label: 'Endpoint', type: 'text', defaultValue: 'http://default' }],
})

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
    repositoryId: REPO_ID,
    pluginTypeId: 'acme.foo',
    permissions: [],
    deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
    hostsRequested: [], hostsGranted: [], allHostsGranted: false,
  })
})

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>{ui}</QueryClientProvider>
    </AppThemeProvider>,
  )
}

function renderUpdate(onClose: () => void) {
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
      onClose={onClose}
    />,
  )
}

describe('SingleStageInstallDialog — update completion feedback', () => {
  it('shows the in-progress indicator while an update install is pending', async () => {
    let resolveInstall: (v: unknown) => void = () => {}
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockImplementation(() => new Promise((resolve) => { resolveInstall = resolve }))
    renderUpdate(vi.fn())

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    expect(await screen.findByTestId('single-update-running')).toBeInTheDocument()
    expect(screen.getByTestId('install-submit')).toBeDisabled()

    resolveInstall({ requiresRestart: false, artifactRejectedReason: null })
  })

  it('confirms completion with the new version and keeps the dialog open (does not self-close)', async () => {
    const onClose = vi.fn()
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    renderUpdate(onClose)

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    const done = await screen.findByTestId('single-update-done')
    expect(done).toHaveTextContent('Updated to v1.1.0.')
    expect(onClose).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: 'Close' })).toBeInTheDocument()
    expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /install/i })).not.toBeInTheDocument()
  })

  it('a FRESH install still self-closes on success', async () => {
    const onClose = vi.fn()
    vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    vi.spyOn(apiClient.plugins, 'createInstance').mockResolvedValue({ id: INSTANCE_ID } as never)
    wrap(
      <PluginInstallDialog
        open
        seedKey={REPO_ID}
        repositoryId={REPO_ID}
        version="1.1.0"
        manifestJson={plainManifestJson}
        target={{ kind: 'install' }}
        onClose={onClose}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(onClose).toHaveBeenCalled())
    expect(screen.queryByTestId('single-update-done')).not.toBeInTheDocument()
  })
})

describe('SingleStageInstallDialog — the permission grant an update submits', () => {
  it('keeps an optional permission granted earlier and omits one the operator never granted', async () => {
    const manifestJson = JSON.stringify({
      pluginTypeId: 'acme.foo',
      version: '1.1.0',
      displayName: 'Manifest Default Name',
      permissions: [
        { code: 'devices.read', required: false },
        { code: 'cache', required: false },
      ],
      configSchema: [{ name: 'endpoint', label: 'Endpoint', type: 'text', defaultValue: 'http://default' }],
    })
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      repositoryId: REPO_ID,
      pluginTypeId: 'acme.foo',
      permissions: [
        { code: 'devices.read', requested: true, required: false, granted: true },
        { code: 'cache', requested: true, required: false, granted: false },
      ],
      deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: false, missingRequiredCodes: [],
      hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    })
    const install = vi.spyOn(apiClient.pluginRepositories, 'install')
      .mockResolvedValue({ requiresRestart: false, artifactRejectedReason: null } as never)
    wrap(
      <PluginInstallDialog
        open
        seedKey={`update-${INSTANCE_ID}-1.1.0`}
        repositoryId={REPO_ID}
        version="1.1.0"
        manifestJson={manifestJson}
        title="Update to v1.1.0"
        target={{ kind: 'changeVersion', instance: { pluginInstanceId: INSTANCE_ID, displayName: 'My Foo', isEnabled: true, currentVersion: '1.0.0' } }}
        currentVersion="1.0.0"
        onClose={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.getByTestId('install-submit')).toBeEnabled())
    await userEvent.click(screen.getByTestId('install-submit'))

    await waitFor(() => expect(install).toHaveBeenCalledTimes(1))
    expect(install.mock.calls[0]![1].grantedPermissions).toEqual(['devices.read'])
  })
})
