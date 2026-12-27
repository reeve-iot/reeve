import { cleanup, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import type { PluginMarketplaceDetail } from '../../contracts/generated/plugins'
import type { WorkloadConsentRenewalResponse } from '../../contracts/generated/workloads'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const path = `/app/admin/plugin-marketplace/${repoId}`

const manifestJson = JSON.stringify({
  pluginTypeId: 'acme-zwave',
  version: '2.0.0',
  displayName: 'Acme Z-Wave',
  dllAssetName: 'Reeve.Plugins.AcmeZwave.dll',
  capabilities: [],
  deployment: { schemaVersion: 1, workloads: [{ id: 'zwave' }] },
})

function detailFixture(): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/zwave',
    displayName: 'Acme Z-Wave',
    author: 'Acme Inc.',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [],
    isInstalled: true,
    installedVersion: '2.0.0',
    deployment: {
      hasDeployment: true,
      workloadKinds: ['Deployment'],
      privileges: ['device'],
      hasUnsupportedPodPatch: false,
      crossRegistry: false,
    },
  }
}

const uncovered: WorkloadConsentRenewalResponse = {
  pluginTypeId: 'acme-zwave',
  workloads: [
    {
      workloadId: 'zwave',
      privileges: [
        { code: 'device', label: 'Opens the device /dev/ttyUSB0', severity: 'danger' },
        { code: 'privileged', label: 'Runs in privileged mode', severity: 'danger' },
      ],
      uncovered: ['privileged'],
      reinstallReason: null,
    },
  ],
  requirementsFingerprint: 'fp-reviewed',
  renewable: true,
  requiresPrivilegedInstall: true,
}

const needsReinstall: WorkloadConsentRenewalResponse = {
  pluginTypeId: 'acme-zwave',
  workloads: [
    {
      workloadId: 'zwave',
      privileges: [{ code: 'networkMode.operatorNetwork', label: 'Joins an operator network', severity: 'danger' }],
      uncovered: ['NetworkMode'],
      reinstallReason: "The workload's network mode changed; reinstall the plugin to consent to it.",
    },
  ],
  requirementsFingerprint: 'fp-reviewed',
  renewable: false,
  requiresPrivilegedInstall: false,
}

const covered: WorkloadConsentRenewalResponse = {
  pluginTypeId: 'acme-zwave',
  workloads: [],
  requirementsFingerprint: null,
  renewable: false,
  requiresPrivilegedInstall: false,
}

const approver = buildUser(['integrations.view', 'integrations.manage', 'workloads.approve'])

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
  vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(uncovered)
  await warmUpRoute({ path, user: approver }, (wait) => screen.findByTestId('workload-consent-renewal-review', {}, wait))
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage workload consent renewal', () => {
  it('lets an approver consent again to what a suspended workload requires now', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const get = vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(uncovered)
    const renew = vi.spyOn(apiClient.workloads.consentRenewal, 'renew').mockImplementation(async () => {
      get.mockResolvedValue(covered)
      return covered
    })

    await renderApp({ path, user: approver })

    await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
    expect(await screen.findByTestId('privilege-privileged')).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('workload-consent-renewal-confirm'))

    expect(renew).toHaveBeenCalledWith('acme-zwave', { requirementsFingerprint: 'fp-reviewed' })
    await waitFor(() => expect(screen.queryByTestId('workload-consent-renewal')).not.toBeInTheDocument())
  })

  it('shows nothing when the recorded consent covers every workload', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const get = vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(covered)

    await renderApp({ path, user: approver })

    await screen.findByTestId('uninstall-type')
    await waitFor(() => expect(get).toHaveBeenCalledWith('acme-zwave', expect.anything()))
    expect(screen.queryByTestId('workload-consent-renewal')).not.toBeInTheDocument()
  })

  it('withholds the consent from an operator without workloads.approve', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(uncovered)
    const renew = vi.spyOn(apiClient.workloads.consentRenewal, 'renew').mockResolvedValue(covered)

    await renderApp({ path, user: buildUser(['integrations.view', 'integrations.manage']) })

    await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
    expect(await screen.findByTestId('workload-consent-renewal-requires-approve')).toBeInTheDocument()
    expect(screen.getByTestId('workload-consent-renewal-confirm')).toBeDisabled()
    expect(renew).not.toHaveBeenCalled()
  })

  it('offers a reinstall instead of consent for a change only a reinstall can consent to', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(needsReinstall)

    await renderApp({ path, user: approver })

    await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
    expect(await screen.findByTestId('workload-consent-renewal-reinstall')).toBeInTheDocument()
    expect(screen.getByTestId('workload-consent-renewal-reinstall-zwave')).toHaveTextContent(/network mode/i)
    expect(screen.queryByTestId('workload-consent-renewal-confirm')).not.toBeInTheDocument()
  })

  it.each([
    { requiresPrivilegedInstall: true, disabled: true },
    { requiresPrivilegedInstall: false, disabled: false },
  ])(
    'follows the server on whether privileged install being off withholds the consent ($requiresPrivilegedInstall)',
    async ({ requiresPrivilegedInstall, disabled }) => {
      vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
      vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue({ ...uncovered, requiresPrivilegedInstall })

      await renderApp({
        path,
        user: buildUser(['integrations.view', 'integrations.manage', 'workloads.approve'], ['Administrator'], {
          matterBridge: true,
          managedFeatures: [],
          privilegedInstall: false,
        }),
      })

      await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
      const confirm = await screen.findByTestId('workload-consent-renewal-confirm')
      if (disabled) expect(confirm).toBeDisabled()
      else expect(confirm).toBeEnabled()
    },
  )

  it('withholds the consent with the reason while pluginInstall is off', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue({ ...uncovered, requiresPrivilegedInstall: false })

    await renderApp({
      path,
      user: buildUser(['integrations.view', 'integrations.manage', 'workloads.approve'], ['Administrator'], {
        matterBridge: true,
        managedFeatures: [],
        pluginInstall: false,
      }),
    })

    await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
    const confirm = await screen.findByTestId('workload-consent-renewal-confirm')
    expect(confirm).toBeDisabled()
    expect(confirm).toHaveAttribute('title', 'Switched off by the deployment')
    expect(within(screen.getByRole('dialog')).getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('reads the requirements again when the server refuses the reviewed consent', async () => {
    vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detailFixture())
    const get = vi.spyOn(apiClient.workloads.consentRenewal, 'get').mockResolvedValue(uncovered)
    vi.spyOn(apiClient.workloads.consentRenewal, 'renew').mockRejectedValue(new Error('changed'))

    await renderApp({ path, user: approver })

    await userEvent.click(await screen.findByTestId('workload-consent-renewal-review'))
    const readsBefore = get.mock.calls.length
    await userEvent.click(await screen.findByTestId('workload-consent-renewal-confirm'))

    await waitFor(() => expect(get.mock.calls.length).toBeGreaterThan(readsBefore))
  })
})
