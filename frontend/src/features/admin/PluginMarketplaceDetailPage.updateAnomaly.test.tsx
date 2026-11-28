import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/http'
import { render } from '../../test/render'
import { InstalledInstanceRow } from './PluginMarketplaceDetailPage'
import type { PluginMarketplaceInstance } from '../../contracts/generated/plugins'

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

const instanceFixture: PluginMarketplaceInstance = {
  pluginInstanceId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  displayName: 'Spotify',
  isEnabled: true,
  currentVersion: '2.0.0',
}

function renderRow() {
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
      pluginTypeId="spotify"
      autoUpdateMode="None"
      installedVersion="2.0.0"
      canManage
      latestVersion="2.0.1"
      latestManifest={null}
      latestManifestJson="{}"
    />,
  )
}

const requiresConfirmationError = new ApiError('Plugin install requires confirmation: unsigned_install', 409, undefined, {
  reason: 'requires_confirmation',
  anomalies: [{ code: 'unsigned_install', severity: 'warning', previous: null, candidate: 'Unsigned' }],
})

describe('PluginMarketplaceDetailPage update — anomaly confirmation', () => {
  it('surfaces the anomaly modal on a 409 requires_confirmation instead of a bare error', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'install').mockRejectedValue(requiresConfirmationError)

    renderRow()
    await userEvent.click(await screen.findByTestId('user-update-btn'))

    await waitFor(() => expect(screen.getByTestId('anomaly-unsigned_install')).toBeInTheDocument())
    expect(screen.getByTestId('anomaly-confirm')).toBeInTheDocument()
  })

  it('re-fires the update with acknowledgedAnomalies after the operator confirms', async () => {
    const installSpy = vi
      .spyOn(apiClient.pluginRepositories, 'install')
      .mockRejectedValueOnce(requiresConfirmationError)
      .mockResolvedValueOnce({
        pluginTypeId: 'acme.spotify',
        version: '2.0.1',
        assemblyPath: '/var/lib/reeve/plugins/acme.spotify/plugin.dll',
        requiresRestart: false,
        artifactRejectedReason: null,
      })

    renderRow()
    await userEvent.click(await screen.findByTestId('user-update-btn'))
    await waitFor(() => expect(screen.getByTestId('anomaly-confirm')).toBeInTheDocument())

    await userEvent.click(screen.getByLabelText('acknowledge-anomalies'))
    await userEvent.click(screen.getByTestId('anomaly-confirm'))

    await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(2))
    expect(installSpy.mock.calls[1][1]).toMatchObject({
      version: '2.0.1',
      acknowledgedAnomalies: ['unsigned_install'],
    })
    await waitFor(() => expect(screen.queryByTestId('anomaly-confirm')).not.toBeInTheDocument())
  })
})
