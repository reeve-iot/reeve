import { cleanup, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { render as renderWithProviders } from '../../test/render'
import { buildPluginInstance } from '../../test/fixtures'
import { PluginInstanceCard } from './PluginInstanceCard'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import type { PluginInstanceResponse, PluginTypeResponse } from '../../contracts/generated/plugins'

const instance: PluginInstanceResponse = buildPluginInstance({
  id: '77777777-7777-7777-7777-777777777777',
  pluginTypeId: 'acme.foo',
  pluginDisplayName: 'Acme Foo',
  displayName: 'My Foo',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-07-21T09:12:00Z',
  healthMessage: null,
  createdAtUtc: '2026-07-01T00:00:00Z',
  config: {},
  signatureStatus: 0,
  artifactRejectedReason: null,
  instanceActions: [],
  views: [],
  manifestJson: null,
  installedVersion: '2.11.7',
})

const pluginType = { pluginTypeId: 'acme.foo', displayName: 'Acme Foo', supportsConfigFlow: false } as unknown as PluginTypeResponse

const noop = () => {}
const handlers = {
  onToggleEnabled: noop, onEdit: noop, onEditConfiguration: noop, onResync: noop,
  onReload: noop, onDiagnostics: noop, onDownloadDiagnostics: noop, onDeployment: noop, onDelete: noop,
}

afterEach(() => { vi.restoreAllMocks(); cleanup() })

describe('PluginInstanceCard', () => {
  it('shows an instance whose delete did not finish as Deleting with its cause and offers only Delete', async () => {
    const onDelete = vi.fn()
    const deleting = buildPluginInstance({
      ...instance,
      isEnabled: false,
      deletingSinceUtc: '2026-07-21T10:00:00Z',
      deletionCause: 'database hiccup',
    })
    renderWithProviders(<PluginInstanceCard instance={deleting} pluginType={pluginType} canManage {...handlers} onDelete={onDelete} />)

    expect(screen.getByTestId('deleting-badge')).toHaveTextContent('Deleting')
    expect(screen.getByText(/database hiccup/)).toBeInTheDocument()
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Deployment' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Delete (retry)' }))
    expect(onDelete).toHaveBeenCalledTimes(1)
  })

  it('offers the delete retry while the instance is Deleting with no cause stored', async () => {
    const onDelete = vi.fn()
    const deleting = buildPluginInstance({ ...instance, isEnabled: false, deletingSinceUtc: '2026-07-21T10:00:00Z', deletionCause: null })
    renderWithProviders(<PluginInstanceCard instance={deleting} pluginType={pluginType} canManage {...handlers} onDelete={onDelete} />)

    expect(screen.getByTestId('deleting-badge')).toHaveTextContent('Deleting')
    expect(screen.queryByText(/delete attempt failed/)).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Delete (retry)' }))
    expect(onDelete).toHaveBeenCalledTimes(1)
  })

  it('says that the plugin still releases while a Deleting instance is enabled', () => {
    const deleting = buildPluginInstance({ ...instance, isEnabled: true, deletingSinceUtc: '2026-07-21T10:00:00Z', deletionCause: null })
    renderWithProviders(<PluginInstanceCard instance={deleting} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByText(/undoing what it set up outside Reeve/)).toBeInTheDocument()
    expect(screen.queryByText(/instance is disabled/)).not.toBeInTheDocument()
  })

  it('renders the instance in its own bounded group with the installed version', () => {
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByRole('group', { name: 'Plugin instance My Foo' })).toBeInTheDocument()
    expect(screen.getByText(/acme\.foo/)).toHaveTextContent('v2.11.7')
  })

  it('does not offer an action flow that needs a client capability', () => {
    const gated = buildPluginInstance({
      ...instance,
      instanceActions: [
        { kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] },
        {
          kind: 'Flow', label: 'Use this phone', actionId: 'phone', supportedDeviceTypes: [],
          requiredClientCapability: 'test.capability',
        },
      ],
    })
    renderWithProviders(<PluginInstanceCard instance={gated} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByRole('button', { name: /pair device/i })).toBeInTheDocument()
    expect(screen.queryByText(/use this phone/i)).not.toBeInTheDocument()
  })

  it('omits the version segment when the installed version is unknown', () => {
    const unknown = buildPluginInstance({ ...instance, installedVersion: null })
    renderWithProviders(<PluginInstanceCard instance={unknown} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.queryByText(/v2\.11\.7/)).not.toBeInTheDocument()
    expect(screen.queryByText(/unknown/i)).not.toBeInTheDocument()
  })

  it('tells a viewer only that the last delete failed', () => {
    const deleting = buildPluginInstance({
      ...instance,
      deletingSinceUtc: '2026-07-21T10:00:00Z',
      deletionCause: '(details withheld)',
    })
    renderWithProviders(<PluginInstanceCard instance={deleting} pluginType={pluginType} canManage={false} {...handlers} />)

    expect(screen.getByRole('alert')).toHaveTextContent(/^The last delete attempt failed\.$/)
  })

  it.each([
    ['artifactRejectedReason', 'artifact-rejected-badge', 'This backend refused the package.'],
    ['hostUpgradeReason', 'host-upgrade-badge', 'This backend is too old to run the package.'],
  ])('gives a viewer only the state behind %s', async (field, badge, state) => {
    const refused = buildPluginInstance({ ...instance, [field]: '(details withheld)' })
    renderWithProviders(<PluginInstanceCard instance={refused} pluginType={pluginType} canManage={false} {...handlers} />)

    await userEvent.hover(screen.getByTestId(badge))

    expect(await screen.findByRole('tooltip')).toHaveTextContent(new RegExp(`^${state.replace('.', '\\.')}$`))
  })

  it('badges a too-old backend', () => {
    const blocked = buildPluginInstance({
      ...instance,
      hostUpgradeReason: 'Manifest requires backend >= 2.39.0; running host is 2.37.1.',
    })
    renderWithProviders(<PluginInstanceCard instance={blocked} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByTestId('host-upgrade-badge')).toBeInTheDocument()
  })

  it('shows the Rejected chip with the reason', async () => {
    const rejected = buildPluginInstance({
      ...instance,
      artifactRejectedReason: 'echo_mismatch',
    })
    renderWithProviders(<PluginInstanceCard instance={rejected} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByTestId('artifact-rejected-badge')).toBeInTheDocument()

    await userEvent.hover(screen.getByTestId('artifact-rejected-badge'))

    expect(await screen.findByRole('tooltip')).toHaveTextContent(
      /echo_mismatch\. Install a different version, or remove the conflict it names/i,
    )
  })

  it('shows Backend too old instead of Rejected when both are set', () => {
    const blocked = buildPluginInstance({
      ...instance,
      hostUpgradeReason: 'Manifest requires backend >= 2.39.0; running host is 2.37.1.',
      artifactRejectedReason: 'echo_mismatch',
    })
    renderWithProviders(<PluginInstanceCard instance={blocked} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByTestId('host-upgrade-badge')).toBeInTheDocument()
    expect(screen.queryByTestId('artifact-rejected-badge')).not.toBeInTheDocument()
  })

  it('keeps rare actions behind the overflow menu', async () => {
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.queryByRole('button', { name: 'Resync' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: /More actions for My Foo/ }))

    expect(screen.getByRole('menuitem', { name: 'Resync' })).toBeInTheDocument()
    expect(screen.getByRole('menuitem', { name: 'Delete' })).toBeInTheDocument()
  })

  it('shows its workload state in place of a Healthy plugin chip while the workload is not settled', () => {
    const replica = buildPluginInstance({ ...instance, healthReplicaId: 'backend-1' })
    renderWithProviders(
      <PluginInstanceCard
        instance={replica}
        pluginType={pluginType}
        canManage
        workloadHealth={{ state: 'Degraded', message: 'Deploy stalled for over 10 min: 0/1 ready.' }}
        {...handlers}
      />,
    )

    expect(screen.getByTestId('workload-health-chip')).toHaveTextContent('Workload Degraded')
    expect(screen.queryByTestId('health-status-chip')).not.toBeInTheDocument()
    expect(screen.queryByText(/Healthy · backend-1/)).not.toBeInTheDocument()
  })

  it('keeps a failing plugin chip beside its workload state, since both need the operator', () => {
    const faulted = buildPluginInstance({ ...instance, healthStatus: 'Faulted' })
    renderWithProviders(
      <PluginInstanceCard
        instance={faulted}
        pluginType={pluginType}
        canManage
        workloadHealth={{ state: 'Failed', message: null }}
        {...handlers}
      />,
    )

    expect(screen.getByTestId('workload-health-chip')).toHaveTextContent('Workload Failed')
    expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Faulted')
  })

  it('shows only the plugin health when its workloads are settled', () => {
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage workloadHealth={null} {...handlers} />)

    expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Healthy')
    expect(screen.queryByTestId('workload-health-chip')).not.toBeInTheDocument()
  })

  it('does not fetch permissions until the access panel is expanded', async () => {
    const spy = vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      repositoryId: 'repo',
      pluginTypeId: instance.pluginTypeId,
      permissions: [],
      deviceTypesRequested: [],
      deviceTypesGranted: [],
      allDeviceTypesGranted: true,
      missingRequiredCodes: [],
      hostsRequested: [],
      hostsGranted: [],
      allHostsGranted: false,
    })
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)

    expect(spy).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: /What this plugin can access/ }))

    expect(spy).toHaveBeenCalledWith(instance.pluginTypeId, expect.anything())
  })
})

describe('PluginInstanceCard with the plugin-install switch off', () => {
  const signIn = (pluginInstall: boolean) => useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall }),
  })

  it('disables the enable switch and Delete while Edit stays available', async () => {
    signIn(false)
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByRole('switch')).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Edit' })).toBeEnabled()
    await userEvent.click(screen.getByRole('button', { name: /more actions for my foo/i }))
    expect(await screen.findByRole('menuitem', { name: 'Delete' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('leaves the enable switch and Delete usable while the switch is on', async () => {
    signIn(true)
    renderWithProviders(<PluginInstanceCard instance={instance} pluginType={pluginType} canManage {...handlers} />)

    expect(screen.getByRole('switch')).toBeEnabled()
    await userEvent.click(screen.getByRole('button', { name: /more actions for my foo/i }))
    expect(await screen.findByRole('menuitem', { name: 'Delete' })).not.toHaveAttribute('aria-disabled', 'true')
  })
})
