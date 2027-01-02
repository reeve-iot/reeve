import { cleanup, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import type {
  PluginMarketplaceDetail,
  PluginMarketplaceInstance,
  PluginPermissionsResponse,
} from '../../contracts/generated/plugins'
import { driveToDeploy, stubWizardEndpoints } from './__testutils__/wizard'
import { changesFrom } from '../../test/changes'

const repoId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const instanceId = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'

const deploymentManifestJson = JSON.stringify({
  pluginTypeId: 'zwave',
  version: '2.0.0',
  displayName: 'Z-Wave',
  capabilities: ['zwave'],
  deployment: { schemaVersion: 1, workloads: [{ id: 'coordinator' }] },
})

const configuredManifestJson = JSON.stringify({
  pluginTypeId: 'acme-foo',
  version: '2.0.0',
  displayName: 'Acme Foo',
  dllAssetName: 'Reeve.Plugins.AcmeFoo.dll',
  capabilities: ['lights'],
  configSchema: [{ name: 'Port', label: 'Port', type: 'text', defaultValue: '80' }],
})

const installedInstance: PluginMarketplaceInstance = {
  pluginInstanceId: instanceId,
  displayName: 'Living room',
  isEnabled: true,
  currentVersion: '1.0.0',
}

function detailFixture(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return {
    repositoryId: repoId,
    slug: 'acme/plugin',
    displayName: 'Plugin',
    author: 'Acme',
    description: 'demo',
    readmeUrl: null,
    latestVersion: '2.0.0',
    signatureStatus: 'Signed',
    capabilities: [],
    screenshotUrls: [],
    iconUrl: null,
    installCount: 1,
    lastUpdatedUtc: '2026-05-20T10:00:00Z',
    manifestJson: configuredManifestJson,
    releases: [{ version: '2.0.0', releasedAtUtc: '2026-05-20T10:00:00Z', changelog: null, installCount: 1 }],
    installedInstances: [],
    autoUpdateMode: 'None',
    isInstalled: false,
    ...overrides,
  }
}

function installedWithoutInstance(overrides: Partial<PluginMarketplaceDetail> = {}): PluginMarketplaceDetail {
  return detailFixture({ isInstalled: true, installedVersion: '1.0.0', installedInstances: [], ...overrides })
}

function emptyPermissions(pluginTypeId: string): PluginPermissionsResponse {
  return {
    repositoryId: repoId,
    pluginTypeId,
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

function typeEntry(pluginTypeId: string, poolId: string | null) {
  return {
    pluginTypeId,
    displayName: pluginTypeId,
    description: '',
    category: 'x',
    instanceCount: 0,
    isLoaded: true,
    loadError: null,
    configurationSchema: [],
    poolId,
    runsInPool: true,
  }
}

function installResponseFor(pluginTypeId: string) {
  return { pluginTypeId, version: '2.0.0', artifactRejectedReason: null }
}

function stubDetail(detail: PluginMarketplaceDetail, pluginTypeId: string) {
  const detailSpy = vi.spyOn(apiClient.pluginMarketplace, 'detail').mockResolvedValue(detail)
  vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
  vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions(pluginTypeId))
  return detailSpy
}

function stubInstall(pluginTypeId: string) {
  const installSpy = vi.spyOn(apiClient.pluginRepositories, 'install').mockResolvedValue(installResponseFor(pluginTypeId))
  const createSpy = vi.spyOn(apiClient.plugins, 'createInstance').mockResolvedValue(buildPluginInstance())
  return { installSpy, createSpy }
}

async function afterTheInstallSettled(
  installSpy: ReturnType<typeof stubInstall>['installSpy'],
  detailSpy: ReturnType<typeof stubDetail>,
) {
  await waitFor(() => expect(installSpy).toHaveBeenCalledTimes(1))
  await installSpy.mock.results[0]!.value
  await changesFrom()('PluginType')
  await waitFor(() => expect(detailSpy.mock.calls.length).toBeGreaterThan(1))
}

async function deployThroughTheWizard() {
  await driveToDeploy()
  await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
  await userEvent.click(screen.getByTestId('workload-deploy-button'))
}

async function theDialogClosed() {
  await waitFor(() => expect(screen.queryByTestId('install-submit')).not.toBeInTheDocument())
}

async function submitTheDialog() {
  const submit = await screen.findByTestId('install-submit')
  await waitFor(() => expect(submit).toBeEnabled())
  await userEvent.click(submit)
}

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage', 'workloads.approve']))
  stubWizardEndpoints()
})

beforeAll(async () => {
  stubDetail(installedWithoutInstance(), 'acme-foo')
  await warmUpRoute(
    { path: `/app/admin/plugin-marketplace/${repoId}` },
    (wait) => screen.findByTestId('user-update-btn', {}, wait),
  )
  vi.restoreAllMocks()
}, 300_000)

describe('PluginMarketplaceDetailPage — a version change of an installed type with no instance', () => {
  it('anInlineUpdateOfADeploymentTypeMissingFromTheTypeListCreatesNothing', async () => {
    const detailSpy = stubDetail(installedWithoutInstance({ manifestJson: deploymentManifestJson }), 'zwave')
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy, createSpy } = stubInstall('zwave')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('user-update-btn'))
    await screen.findByTestId('consent-ack')

    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()

    await deployThroughTheWizard()
    await afterTheInstallSettled(installSpy, detailSpy)

    const body = installSpy.mock.calls[0]![1]
    expect(body).not.toHaveProperty('poolId')
    expect(body).not.toHaveProperty('instanceId')
    expect(createSpy).not.toHaveBeenCalled()
  })

  it('anInlineUpdateOfAnUnplacedTypeOffersThePickerAndCreatesNoInstance', async () => {
    const detailSpy = stubDetail(installedWithoutInstance(), 'acme-foo')
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([typeEntry('acme-foo', null) as never])
    const { installSpy, createSpy } = stubInstall('acme-foo')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    const update = await screen.findByTestId('user-update-btn')
    await waitFor(() => expect(update).toBeEnabled())
    await userEvent.click(update)

    await screen.findByTestId('pool-picker')
    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
    await submitTheDialog()
    await afterTheInstallSettled(installSpy, detailSpy)
    await theDialogClosed()

    const body = installSpy.mock.calls[0]![1]
    expect(body).toMatchObject({ version: '2.0.0', poolId: 'default' })
    expect(body).not.toHaveProperty('instanceId')
    expect(body).not.toHaveProperty('config')
    expect(createSpy).not.toHaveBeenCalled()
  })

  it('theUpdateDeepLinkOnADeploymentTypeWithoutAnInstanceCreatesNothing', async () => {
    const detailSpy = stubDetail(installedWithoutInstance({ manifestJson: deploymentManifestJson }), 'zwave')
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy, createSpy } = stubInstall('zwave')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?update=1` })
    await screen.findByTestId('consent-ack')

    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()

    await deployThroughTheWizard()
    await afterTheInstallSettled(installSpy, detailSpy)

    const body = installSpy.mock.calls[0]![1]
    expect(body).not.toHaveProperty('poolId')
    expect(body).not.toHaveProperty('instanceId')
    expect(createSpy).not.toHaveBeenCalled()
  })

  it('aSourceSwitchWithoutAnInstanceOffersNoInstanceFieldsAndNoPool', async () => {
    const detailSpy = stubDetail(
      detailFixture({
        installedFrom: { repositoryId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', slug: 'acme/original', installedVersion: '1.0.0', instances: [] },
      }),
      'acme-foo',
    )
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy, createSpy } = stubInstall('acme-foo')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('switch-source'))
    await screen.findByTestId('source-switch-notice')

    expect(screen.queryByLabelText(/instance display name/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('pool-picker')).not.toBeInTheDocument()
    await submitTheDialog()
    await afterTheInstallSettled(installSpy, detailSpy)
    await theDialogClosed()

    const body = installSpy.mock.calls[0]![1]
    expect(body).not.toHaveProperty('poolId')
    expect(body).not.toHaveProperty('instanceId')
    expect(createSpy).not.toHaveBeenCalled()
  })
})

describe('PluginMarketplaceDetailPage — the install target of an instance and of a fresh install', () => {
  it('anInlineUpdateOfAnUnplacedInstanceSendsItsIdAndThePoolAndCreatesNothing', async () => {
    const detailSpy = stubDetail(installedWithoutInstance({ installedInstances: [installedInstance] }), 'acme-foo')
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([typeEntry('acme-foo', null) as never])
    const { installSpy, createSpy } = stubInstall('acme-foo')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    const update = await screen.findByTestId('user-update-btn')
    await waitFor(() => expect(update).toBeEnabled())
    await userEvent.click(update)

    await screen.findByTestId('pool-picker')
    await submitTheDialog()
    await afterTheInstallSettled(installSpy, detailSpy)

    expect(installSpy.mock.calls[0]![1]).toMatchObject({ instanceId, poolId: 'default' })
    expect(createSpy).not.toHaveBeenCalled()
  })

  it('theInstallDeepLinkOnANotInstalledTypeOffersInstanceFieldsAndThePoolAndCreatesTheInstance', async () => {
    const detailSpy = stubDetail(detailFixture(), 'acme-foo')
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy, createSpy } = stubInstall('acme-foo')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })

    expect(await screen.findByLabelText(/instance display name/i)).toBeInTheDocument()
    expect(await screen.findByTestId('pool-picker')).toBeInTheDocument()
    await submitTheDialog()
    await afterTheInstallSettled(installSpy, detailSpy)

    expect(installSpy.mock.calls[0]![1]).toMatchObject({ poolId: 'default' })
    expect(installSpy.mock.calls[0]![1]).not.toHaveProperty('instanceId')
    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
  })
})

describe('PluginMarketplaceDetailPage — the install target while the dialog is open', () => {
  it('aFreshWizardInstallStaysAnInstallWhenTheDetailReportsTheTypeInstalledAfterwards', async () => {
    const created = { ...installedInstance, displayName: 'Z-Wave' }
    const detailSpy = vi
      .spyOn(apiClient.pluginMarketplace, 'detail')
      .mockResolvedValueOnce(detailFixture({ manifestJson: deploymentManifestJson }))
      .mockResolvedValue(
        installedWithoutInstance({ manifestJson: deploymentManifestJson, installedInstances: [created] }),
      )
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions('zwave'))
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy, createSpy } = stubInstall('zwave')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}?install=1` })
    await screen.findByLabelText(/instance display name/i)
    await driveToDeploy()
    const stepsBefore = document.querySelectorAll('.MuiStepLabel-root').length
    await waitFor(() => expect(screen.getByTestId('workload-deploy-button')).toBeEnabled())
    await userEvent.click(screen.getByTestId('workload-deploy-button'))
    await afterTheInstallSettled(installSpy, detailSpy)
    await waitFor(() => expect(createSpy).toHaveBeenCalledTimes(1))
    await screen.findByTestId('user-update-btn')

    expect(screen.queryByText(/Updating instance/i)).not.toBeInTheDocument()
    expect(document.querySelectorAll('.MuiStepLabel-root')).toHaveLength(stepsBefore)
    expect(stepsBefore).toBeGreaterThan(2)
    expect(screen.getByTestId('pool-picker')).toBeInTheDocument()
  })
})

describe('PluginMarketplaceDetailPage — the session of a source switch through the wizard', () => {
  it('aSourceSwitchKeepsItsTitleAndNoticeAfterTheDetailRefetch', async () => {
    const switching = detailFixture({
      manifestJson: deploymentManifestJson,
      installedFrom: { repositoryId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', slug: 'acme/original', installedVersion: '1.0.0', instances: [installedInstance] },
    })
    const detailSpy = vi
      .spyOn(apiClient.pluginMarketplace, 'detail')
      .mockResolvedValueOnce(switching)
      .mockResolvedValue(installedWithoutInstance({ manifestJson: deploymentManifestJson, installedInstances: [installedInstance] }))
    vi.spyOn(apiClient.pluginMarketplace, 'getAutoUpdate').mockResolvedValue(null)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(emptyPermissions('zwave'))
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    const { installSpy } = stubInstall('zwave')

    await renderApp({ path: `/app/admin/plugin-marketplace/${repoId}` })
    await userEvent.click(await screen.findByTestId('switch-source'))
    await screen.findByTestId('source-switch-notice')
    expect(screen.getByRole('dialog')).toHaveTextContent('Switch plugin source')
    await deployThroughTheWizard()
    await afterTheInstallSettled(installSpy, detailSpy)
    await screen.findByTestId('user-update-btn')

    expect(screen.getByTestId('source-switch-notice')).toHaveTextContent('acme/original')
    expect(screen.getByRole('dialog')).toHaveTextContent('Switch plugin source')
    expect(screen.getByRole('dialog')).not.toHaveTextContent('Install plugin')
  })
})
