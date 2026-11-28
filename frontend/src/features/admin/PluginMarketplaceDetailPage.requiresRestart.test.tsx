import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { render } from '../../test/render'
import { InstalledInstanceRow } from './PluginMarketplaceDetailPage'
import type { PluginMarketplaceInstance } from '../../contracts/generated/plugins'

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

const instanceFixture: PluginMarketplaceInstance = {
  pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  displayName: 'WASM Demo Instance',
  isEnabled: true,
  currentVersion: '1.0.0',
}

const PluginMarketplaceDetailHarness = {
  renderWithUpdateAvailable() {
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      permissions: [],
      deviceTypesGranted: [],
      hostsGranted: [],
      allHostsGranted: false,
    } as never)

    render(
      <InstalledInstanceRow
        repositoryId="aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
        instance={instanceFixture}
        pluginTypeId="wasm.demo"
        autoUpdateMode="None"
        installedVersion="1.0.0"
        canManage
        latestVersion="2.0.0"
        latestManifest={null}
        latestManifestJson="{}"
      />,
    )
  },
  async confirmInstall() {
    const button = await screen.findByTestId('user-update-btn')
    await userEvent.click(button)
  },
}

describe('PluginMarketplaceDetailPage install requires-restart', () => {
  it('shows a restart Snackbar when the install response RequiresRestart is true', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'wasm.demo',
      version: '1.0.0',
      assemblyPath: '/var/lib/reeve/plugins/wasm.demo/plugin.wasm',
      requiresRestart: true,
      artifactRejectedReason: null,
    })

    PluginMarketplaceDetailHarness.renderWithUpdateAvailable()
    await PluginMarketplaceDetailHarness.confirmInstall()

    await waitFor(() =>
      expect(screen.getByTestId('install-requires-restart-snackbar')).toBeInTheDocument(),
    )
    expect(screen.getByTestId('install-requires-restart-snackbar')).toHaveTextContent(
      /restart the service/i,
    )
  })

  it('does not show the restart Snackbar when RequiresRestart is false', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue({
      pluginTypeId: 'wasm.demo',
      version: '1.0.0',
      assemblyPath: '/var/lib/reeve/plugins/wasm.demo/plugin.wasm',
      requiresRestart: false,
      artifactRejectedReason: null,
    })

    PluginMarketplaceDetailHarness.renderWithUpdateAvailable()
    await PluginMarketplaceDetailHarness.confirmInstall()

    await waitFor(() => expect(apiClient.pluginRepositories.install).toHaveBeenCalled())
    expect(screen.queryByTestId('install-requires-restart-snackbar')).not.toBeInTheDocument()
  })
})
