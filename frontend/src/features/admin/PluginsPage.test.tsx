import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildPluginInstance } from '../../test/fixtures'
import { server } from '../../test/server'
import type { PluginInstanceResponse, PluginOperation, PluginTypeResponse } from '../../contracts/generated/plugins'

const pluginTypeFixture: PluginTypeResponse = {
  pluginTypeId: 'zigbee2mqtt',
  displayName: 'Zigbee2MQTT',
  description: 'Zigbee integration via MQTT',
  category: 'Input',
  instanceCount: 1,
  isLoaded: true,
  loadError: null,
  configurationSchema: [],
}

const pluginInstanceFixture: PluginInstanceResponse = buildPluginInstance({
  id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  pluginTypeId: 'zigbee2mqtt',
  pluginDisplayName: 'Zigbee2MQTT',
  displayName: 'My Zigbee Bridge',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-03-31T18:00:00Z',
  healthMessage: null,
  createdAtUtc: '2026-01-01T00:00:00Z',
  config: { mqttTopic: 'zigbee2mqtt' },
})

const idA = '11111111-1111-4111-8111-111111111111'
const idB = '22222222-2222-4222-8222-222222222222'

function instanceFixture({
  id,
  displayName,
  ...overrides
}: Partial<PluginInstanceResponse> & { id: string; displayName: string }): PluginInstanceResponse {
  return buildPluginInstance({ ...pluginInstanceFixture, id, displayName, ...overrides })
}

const configFlowPluginType: PluginTypeResponse = {
  pluginTypeId: 'smart-thermostat',
  displayName: 'Smart Thermostat',
  description: 'Multi-step thermostat integration',
  category: 'Input',
  instanceCount: 1,
  isLoaded: true,
  loadError: null,
  configurationSchema: [],
  supportsConfigFlow: true,
}

const configFlowPluginInstance: PluginInstanceResponse = buildPluginInstance({
  id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
  pluginTypeId: 'smart-thermostat',
  pluginDisplayName: 'Smart Thermostat',
  displayName: 'Living Room Thermostat',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-05-01T10:00:00Z',
  healthMessage: null,
  createdAtUtc: '2026-02-01T00:00:00Z',
  config: {},
})

const actionFlowPluginInstance: PluginInstanceResponse = buildPluginInstance({
  id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
  pluginTypeId: 'smart-thermostat',
  pluginDisplayName: 'Smart Thermostat',
  displayName: 'Hallway Thermostat',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-05-01T10:00:00Z',
  healthMessage: null,
  createdAtUtc: '2026-02-01T00:00:00Z',
  config: {},
  instanceActions: [{ kind: 'Flow', label: 'Pair device', actionId: 'commission', supportedDeviceTypes: [] }],
})

const viewsPluginInstance: PluginInstanceResponse = buildPluginInstance({
  id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
  pluginTypeId: 'smart-thermostat',
  pluginDisplayName: 'Smart Thermostat',
  displayName: 'Bedroom Thermostat',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-05-01T10:00:00Z',
  healthMessage: null,
  createdAtUtc: '2026-02-01T00:00:00Z',
  config: {},
  views: [{ viewId: 'status', label: 'Status' }],
})

const secondPluginType: PluginTypeResponse = {
  pluginTypeId: 'discovery-host',
  displayName: 'Discovery Host',
  description: 'First-party device discovery service',
  category: 'Input',
  instanceCount: 1,
  isLoaded: true,
  loadError: null,
  configurationSchema: [],
}

const secondPluginInstance: PluginInstanceResponse = buildPluginInstance({
  id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
  pluginTypeId: 'discovery-host',
  pluginDisplayName: 'Discovery Host Integration',
  displayName: 'Discovery Host',
  isEnabled: true,
  healthStatus: 'Healthy',
  lastSuccessfulCheckAtUtc: '2026-05-01T10:00:00Z',
  healthMessage: null,
  createdAtUtc: '2026-02-01T00:00:00Z',
  config: {},
})

async function clickInstanceMenuItem(itemName: RegExp, instanceName = 'My Zigbee Bridge') {
  await userEvent.click(
    screen.getByRole('button', { name: new RegExp(`More actions for ${instanceName}`, 'i') }),
  )
  await userEvent.click(await screen.findByRole('menuitem', { name: itemName }))
}

afterEach(() => {
  vi.restoreAllMocks()
})

beforeAll(async () => {
  vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
  vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
  await warmUpRoute({ path: '/app/admin/plugins' }, (wait) => screen.findByText('My Zigbee Bridge', {}, wait))
  vi.restoreAllMocks()
})

describe('PluginsPage', () => {
  it('shows restricted message when user lacks integrations.manage permission', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({
      path: '/app/admin/plugins',
      user: {
        id: 'user-1',
        userName: 'user',
        displayName: 'User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })

    expect(await screen.findByText(/plugin management is restricted/i)).toBeInTheDocument()
  })

  it('renders empty state when no plugin instances exist', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByText(/no plugin instances configured/i)).toBeInTheDocument()
  })

  it('renders each instance as its own bounded card', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
      instanceFixture({ id: idA, displayName: 'Foo A' }),
      instanceFixture({ id: idB, displayName: 'Foo B' }),
    ])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByRole('group', { name: 'Plugin instance Foo A' })).toBeInTheDocument()
    expect(screen.getByRole('group', { name: 'Plugin instance Foo B' })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: /More actions for/ })).toHaveLength(2)
  })

  it('renders plugin instances list', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByText('My Zigbee Bridge')).toBeInTheDocument()
    expect(screen.getByText('Zigbee2MQTT')).toBeInTheDocument()
    expect(screen.getByText('Healthy')).toBeInTheDocument()
  })

  it('shows a stalled workload on its plugin card instead of the plugin\'s Healthy', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({
      instances: [{
        id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', pluginInstanceId: pluginInstanceFixture.id, pluginTypeId: 'zigbee2mqtt',
        workloadId: 'bridge', state: 'Degraded', stateReason: 'Provisioning', observeOnly: false, restartCount: 0,
        stateMessage: 'Deploy stalled for over 10 min: 0/1 ready.',
      }],
      pluginHealth: [{ pluginInstanceId: pluginInstanceFixture.id, aggregateState: 'Degraded', anySuspended: false }],
    })

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByTestId('workload-health-chip')).toHaveTextContent('Workload Degraded')
    expect(screen.queryByTestId('health-status-chip')).not.toBeInTheDocument()
  })

  it('shows enabled/disabled chip for plugin instance', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    expect(screen.getAllByText('Enabled').length).toBeGreaterThan(0)
  })

  it('leaves an instance enabled when its disable confirmation is cancelled', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    const setEnabled = vi.spyOn(apiClient.plugins, 'setEnabled')

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await userEvent.click(screen.getByRole('switch', { name: /enabled|disabled/i }))
    const confirm = await screen.findByTestId('plugin-disable-confirm')
    expect(confirm).toHaveTextContent(/stop updating and cannot be controlled/)
    await userEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))

    expect(screen.queryByTestId('plugin-disable-confirm')).toBeNull()
    expect(screen.getByRole('switch', { name: /enabled|disabled/i })).toBeChecked()
    expect(setEnabled).not.toHaveBeenCalled()
  })

  it('keeps one instance\'s disable confirmation open while another instance is enabled', async () => {
    const disabledBridge = { ...pluginInstanceFixture, isEnabled: false }
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture, secondPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([disabledBridge, secondPluginInstance])
    const setEnabled = vi
      .spyOn(apiClient.plugins, 'setEnabled')
      .mockResolvedValue({ ...disabledBridge, isEnabled: true })

    await renderApp({ path: '/app/admin/plugins' })

    const host = await screen.findByRole('group', { name: /Plugin instance Discovery Host/i })
    const bridge = screen.getByRole('group', { name: /Plugin instance My Zigbee Bridge/i })
    await userEvent.click(within(host).getByRole('switch', { name: /enabled|disabled/i }))
    await within(host).findByTestId('plugin-disable-confirm')

    await userEvent.click(within(bridge).getByRole('switch', { name: /enabled|disabled/i }))

    await waitFor(() => expect(setEnabled).toHaveBeenCalledWith(disabledBridge.id, { isEnabled: true }))
    expect(within(host).getByTestId('plugin-disable-confirm')).toBeInTheDocument()
  })

  it('renders Add instance button', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByRole('button', { name: /add instance/i })).toBeInTheDocument()
  })

  it('switches to Available plugins tab', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugins' })

    const tab = await screen.findByRole('tab', { name: /available plugins/i })
    await userEvent.click(tab)

    expect(await screen.findByText('Zigbee2MQTT')).toBeInTheDocument()
    expect(screen.getByText('Zigbee integration via MQTT')).toBeInTheDocument()
  })

  it('shows a chip with the pool of every placed type and a warning chip for a pooled type that is not assigned', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([
      { ...pluginTypeFixture, poolId: 'garage', runsInPool: true },
      { ...secondPluginType, poolId: 'default', runsInPool: true },
      { ...configFlowPluginType, poolId: null, runsInPool: true },
      { ...secondPluginType, pluginTypeId: 'acme/local-widget', displayName: 'Local widget', poolId: null, runsInPool: false },
    ])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugins' })
    await userEvent.click(await screen.findByRole('tab', { name: /available plugins/i }))

    const chip = await screen.findByRole('link', { name: 'Pool: garage' })
    expect(chip).toHaveAttribute('href', '/app/admin/plugin-pools')
    expect(within(screen.getByRole('group', { name: 'Plugin type Zigbee2MQTT' })).getByRole('link', { name: 'Pool: garage' }))
      .toBe(chip)
    expect(screen.getByRole('link', { name: 'Pool: default' })).toHaveAttribute('href', '/app/admin/plugin-pools')
    const unassigned = screen.getByRole('link', { name: 'Not assigned to a pool' })
    expect(unassigned).toHaveAttribute('href', '/app/admin/plugin-pools')
    expect(within(screen.getByRole('group', { name: `Plugin type ${configFlowPluginType.displayName}` })).getByRole('link', { name: 'Not assigned to a pool' }))
      .toBe(unassigned)
    expect(screen.getAllByText(/^Pool: /)).toHaveLength(2)
    expect(screen.getAllByText('Not assigned to a pool')).toHaveLength(1)
  })

  it('shows that no plugin is installed in types tab', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugins' })

    const tab = await screen.findByRole('tab', { name: /available plugins/i })
    await userEvent.click(tab)

    expect(await screen.findByText(/no plugins installed/i)).toBeInTheDocument()
  })

  it('shows delete confirmation when delete button is clicked', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)

    expect(await screen.findByText(/devices that come only from this plugin will be deleted/i)).toBeInTheDocument()
  })

  it('a delete refused because utility meters read from the plugin devices keeps the dialog open with the reason', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    const reason =
      "Plugin instance 'My Zigbee Bridge' was not deleted: utility meter 'Main meter' reads from its devices. Point the meter at another device or delete it first."
    server.use(
      http.delete('*/api/plugins/instances/:id', () =>
        HttpResponse.json(
          { status: 409, title: 'Utility meters read from this plugin', detail: reason, reason: 'utility_meters_use_devices', meters: ['Main meter'] },
          { status: 409 },
        ),
      ),
    )

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)
    expect(await screen.findByText(/a device that feeds a utility meter blocks the delete/i)).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: /confirm delete/i }))

    expect((await screen.findAllByText(reason)).length).toBeGreaterThan(0)
    expect(screen.getByRole('button', { name: /confirm delete/i })).toBeEnabled()
  })

  it('shows instance health message when present', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
      { ...pluginInstanceFixture, healthMessage: 'Connection timeout' },
    ])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByText('Connection timeout')).toBeInTheDocument()
  })

  it('attributes the health status to the replica that reported it', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
      {
        ...pluginInstanceFixture,
        healthStatus: 'Faulted',
        healthMessage: 'Instance is not running.',
        healthReplicaId: 'reeve-backend-0',
      },
    ])

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Faulted · reeve-backend-0')
    expect(screen.getByText(/last healthy check \(any replica\)/i)).toBeInTheDocument()
  })

  it('renders the bare health status when the backend sends no replica id', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    expect(screen.getByTestId('health-status-chip')).toHaveTextContent(/^Healthy$/)
  })

  it('shows the operation of each plugin on its instance and on its type', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture, secondPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture, secondPluginInstance])
    const operation: PluginOperation = {
      id: 'abababab-abab-4bab-8bab-abababababab', pluginTypeId: pluginTypeFixture.pluginTypeId, kind: 'Update', phase: 'UpdatingContainers',
      fromVersion: '1.0.0', toVersion: '2.3.0', reasonCode: null, reason: null, startedUtc: '2026-05-01T10:00:00Z',
      changedUtc: '2026-05-01T10:00:00Z', finishedUtc: null, workloadUpdateIntentId: null,
    }
    vi.spyOn(apiClient.plugins, 'getOperations').mockResolvedValue([
      operation,
      {
        ...operation, id: 'acacacac-acac-4cac-8cac-acacacacacac', pluginTypeId: secondPluginType.pluginTypeId, phase: 'Failed',
        reason: 'The plugin pool does not answer.', finishedUtc: '2026-05-01T10:01:00Z',
      },
    ])

    await renderApp({ path: '/app/admin/plugins' })

    const updating = within(await screen.findByRole('group', { name: 'Plugin instance My Zigbee Bridge' }))
    expect(await updating.findByRole('link', { name: 'View the update' })).toHaveAttribute('href', `/app/admin/plugins/${pluginInstanceFixture.id}/deployment`)
    expect(within(screen.getByRole('group', { name: 'Plugin instance Discovery Host' })).getByRole('status'))
      .toHaveTextContent('Installing 2.3.0 failed: The plugin pool does not answer.')

    await userEvent.click(screen.getByRole('tab', { name: 'Available plugins' }))

    expect(within(screen.getByRole('group', { name: `Plugin type ${pluginTypeFixture.displayName}` })).getByRole('status'))
      .toHaveTextContent('Updating the containers')
  })
})

describe('PluginsPage diagnostics download', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  function stubAnchorDownload() {
    const createObjectURLSpy = vi
      .spyOn(URL, 'createObjectURL')
      .mockReturnValue('blob:http://localhost/fake-uuid')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined)

    const clickedAnchors: HTMLAnchorElement[] = []
    const clickSpy = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(function mockClick(this: HTMLAnchorElement) {
        clickedAnchors.push(this)
      })

    return { createObjectURLSpy, clickSpy, clickedAnchors }
  }

  it('calls downloadDiagnostics with the instance id when the menu item is clicked', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    const blob = new Blob(['{"test":"data"}'], { type: 'application/json' })
    const filename = `diagnostics-zigbee2mqtt-${pluginInstanceFixture.id}-20260520T120000Z.json`
    const downloadSpy = vi
      .spyOn(apiClient.plugins, 'downloadDiagnostics')
      .mockResolvedValue({ blob, filename })

    stubAnchorDownload()

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/download diagnostics/i)

    await waitFor(() => {
      expect(downloadSpy).toHaveBeenCalledWith(pluginInstanceFixture.id)
    })
  })

  it('creates a blob object URL and triggers an anchor download with the server-supplied filename', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    const blob = new Blob(['{"diagnostics":"data"}'], { type: 'application/json' })
    const filename = `diagnostics-zigbee2mqtt-${pluginInstanceFixture.id}-20260520T130000Z.json`
    vi.spyOn(apiClient.plugins, 'downloadDiagnostics').mockResolvedValue({ blob, filename })

    const { clickSpy, createObjectURLSpy, clickedAnchors } = stubAnchorDownload()

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/download diagnostics/i)

    await waitFor(() => {
      expect(createObjectURLSpy).toHaveBeenCalledWith(blob)
      expect(clickSpy).toHaveBeenCalled()
    })

    const anchor = clickedAnchors[clickedAnchors.length - 1]
    expect(anchor).toBeTruthy()
    expect(anchor.download).toBe(filename)
    expect(anchor.href).toContain('blob:')
  })

  it('closes the overflow menu after a diagnostics download is selected', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    const blob = new Blob(['{}'], { type: 'application/json' })
    vi.spyOn(apiClient.plugins, 'downloadDiagnostics').mockResolvedValue({
      blob,
      filename: 'diagnostics-test.json',
    })

    stubAnchorDownload()

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/download diagnostics/i)

    await waitFor(() => {
      expect(screen.queryByRole('menuitem', { name: /download diagnostics/i })).toBeNull()
    })
  })
})

describe('PluginsPage config-flow install consent', () => {
  function consentType(overrides: Partial<PluginTypeResponse>): PluginTypeResponse {
    return {
      ...configFlowPluginType,
      requestedPermissions: [{ code: 'http.outbound', required: false }],
      requestedDeviceTypes: [],
      requestedHosts: [],
      ...overrides,
    }
  }

  async function installViaConfigFlow(pluginType: PluginTypeResponse) {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])
    vi.spyOn(apiClient.configFlow, 'start').mockResolvedValue({
      flowId: 'install-flow-1',
      step: {
        id: 'step-connect',
        title: 'Connect',
        description: null,
        mode: 'Form',
        fields: [],
        oAuthAuthorizationUrl: null,
        pollIntervalMs: null,
        allowBack: false,
      },
    })
    vi.spyOn(apiClient.configFlow, 'submit').mockResolvedValue({
      done: true,
      pluginInstanceId: configFlowPluginInstance.id,
      step: null,
      error: false,
      retry: false,
      poll: false,
      message: null,
      pollIntervalMs: null,
      actionResult: null,
    })

    await renderApp({ path: '/app/admin/plugins' })

    await userEvent.click(await screen.findByRole('tab', { name: /available plugins/i }))
    await userEvent.click(await screen.findByRole('button', { name: /add instance/i }))
    await userEvent.click(await screen.findByRole('button', { name: /^next$/i }, { timeout: 10000 }))
  }

  it('skips consent when the grant is already recorded, even with no instance yet', async () => {
    await installViaConfigFlow(consentType({ requiresConsent: false, instanceCount: 0 }))

    expect(
      await screen.findByText(/plugin instance created successfully/i, undefined, { timeout: 10000 }),
    ).toBeInTheDocument()
    expect(screen.queryByTestId('perm-row-http.outbound')).toBeNull()
    expect(screen.queryByRole('button', { name: /grant & finish/i })).toBeNull()
  }, 20000)

  it('shows consent when no grant is recorded, even though an instance already exists', async () => {
    await installViaConfigFlow(consentType({ requiresConsent: true, instanceCount: 1 }))

    expect(
      await screen.findByTestId('perm-row-http.outbound', undefined, { timeout: 10000 }),
    ).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /grant & finish/i })).toBeInTheDocument()
  }, 20000)
})

describe('PluginsPage options-flow entry', () => {
  it('"Edit configuration" button is NOT shown for plugins without supportsConfigFlow', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    expect(screen.queryByRole('button', { name: /edit configuration/i })).toBeNull()
  })

  it('"Edit configuration" button IS shown for plugins with supportsConfigFlow=true', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([configFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByRole('button', { name: /edit configuration/i })).toBeInTheDocument()
  })

  it('clicking "Edit configuration" calls POST options-flow/start and opens the dialog', async () => {
    const startSpy = vi.spyOn(apiClient.optionsFlow, 'start').mockResolvedValue({
      flowId: 'opts-flow-xyz',
      step: {
        id: 'step-network',
        title: 'Network settings',
        mode: 'Form',
        fields: [],
        allowBack: false,
      },
    })

    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([configFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    const editBtn = await screen.findByRole('button', { name: /edit configuration/i })
    await userEvent.click(editBtn)

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(configFlowPluginInstance.id)
    })

    expect(
      await screen.findByRole('dialog', undefined, { timeout: 10000 }),
    ).toBeInTheDocument()
  }, 20000)

  const addressStep = {
    id: 'device',
    title: 'Thermostat',
    mode: 'Form' as const,
    fields: [
      { name: 'host', label: 'Address', type: 'Text' as const, required: true, sensitive: false, defaultValue: null, description: null },
      { name: 'verify', label: 'Check the certificate', type: 'Boolean' as const, required: false, sensitive: false, defaultValue: 'true', description: null },
      { name: 'token', label: 'Token', type: 'Password' as const, required: false, sensitive: true, defaultValue: null, description: null },
    ],
    allowBack: false,
  }

  it('"Edit configuration" opens the first step with the saved values, but not with a secret', async () => {
    vi.spyOn(apiClient.optionsFlow, 'start').mockResolvedValue({ flowId: 'opts-1', step: addressStep })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
      { ...configFlowPluginInstance, config: { host: '192.0.2.20', verify: 'False', token: '***' } },
    ])

    await renderApp({ path: '/app/admin/plugins' })
    await userEvent.click(await screen.findByRole('button', { name: /edit configuration/i }))

    expect(await screen.findByLabelText(/^Address/, undefined, { timeout: 10000 })).toHaveValue('192.0.2.20')
    expect(screen.getByRole('checkbox', { name: /check the certificate/i })).not.toBeChecked()
    expect(screen.getByLabelText(/^Token/)).toHaveValue('')
  }, 20000)

  it('a discovered device opens the config flow of its plugin with the address that was found', async () => {
    vi.spyOn(apiClient.configFlow, 'start').mockResolvedValue({ flowId: 'flow-1', step: addressStep })
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])
    vi.spyOn(apiClient.discovery, 'getCandidates').mockResolvedValue([
      {
        id: idA,
        type: 'ssdp',
        identifier: 'hallway',
        suggestedPluginTypeId: configFlowPluginType.pluginTypeId,
        metadataJson: '{}',
        firstSeenUtc: '2026-06-26T00:00:00Z',
        lastSeenUtc: '2026-06-26T00:00:00Z',
        expiresAtUtc: '2030-01-01T00:00:00Z',
        dismissedAtUtc: null,
        prefillConfig: { host: '192.0.2.21' },
      },
    ])

    await renderApp({ path: '/app/discovered-devices' })
    await userEvent.click(await screen.findByRole('button', { name: /configure with smart-thermostat/i }, { timeout: 10000 }))

    expect(await screen.findByLabelText(/^Address/, undefined, { timeout: 10000 })).toHaveValue('192.0.2.21')
    expect(screen.getByRole('checkbox', { name: /check the certificate/i })).toBeChecked()
  }, 30000)

  it('Try again after an options-flow error starts a new options flow and shows its first step', async () => {
    const step = (id: string, title: string) => ({ id, title, mode: 'Form' as const, fields: [], allowBack: false })
    const startSpy = vi
      .spyOn(apiClient.optionsFlow, 'start')
      .mockResolvedValueOnce({ flowId: 'opts-1', step: step('s1', 'First attempt') })
      .mockResolvedValueOnce({ flowId: 'opts-2', step: step('s2', 'Second attempt') })
    vi.spyOn(apiClient.configFlow, 'submit').mockResolvedValue({ error: true, message: 'Rejected.' } as never)
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([configFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    await userEvent.click(await screen.findByRole('button', { name: /edit configuration/i }))
    await userEvent.click(await screen.findByRole('button', { name: /^next$/i }, { timeout: 10000 }))
    await userEvent.click(await screen.findByRole('button', { name: /try again/i }))

    expect(await screen.findByText('Second attempt')).toBeInTheDocument()
    expect(startSpy).toHaveBeenCalledTimes(2)
    expect(startSpy).toHaveBeenLastCalledWith(configFlowPluginInstance.id)
  }, 30000)

  it('shows an error snackbar when options-flow start fails', async () => {
    vi.spyOn(apiClient.optionsFlow, 'start').mockRejectedValue(
      new Error('Plugin refused the options flow request'),
    )
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([configFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    const editBtn = await screen.findByRole('button', { name: /edit configuration/i })
    await userEvent.click(editBtn)

    expect(
      await screen.findByText(/plugin refused the options flow request/i, undefined, {
        timeout: 10000,
      }),
    ).toBeInTheDocument()
  }, 20000)
})

describe('PluginsPage action-flow entry', () => {
  it('renders a button for an instanceAction with kind "Flow"', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([actionFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByRole('button', { name: /pair device/i })).toBeInTheDocument()
  })

  it('clicking the Flow button calls POST actions/{actionId}/start and opens the dialog', async () => {
    const startSpy = vi.spyOn(apiClient.actionFlow, 'start').mockResolvedValue({
      flowId: 'action-flow-xyz',
      step: {
        id: 'step-commission',
        title: 'Scan QR code',
        mode: 'Form',
        fields: [],
        allowBack: false,
      },
    })

    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([actionFlowPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    const flowBtn = await screen.findByRole('button', { name: /pair device/i })
    await userEvent.click(flowBtn)

    await waitFor(() => {
      expect(startSpy).toHaveBeenCalledWith(actionFlowPluginInstance.id, 'commission')
    })

    expect(
      await screen.findByRole('dialog', undefined, { timeout: 10000 }),
    ).toBeInTheDocument()
  }, 20000)
})

describe('PluginsPage plugin views', () => {
  it('renders a button per instance.views entry', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([viewsPluginInstance])

    await renderApp({ path: '/app/admin/plugins' })

    expect(await screen.findByRole('button', { name: /^status$/i })).toBeInTheDocument()
  })

  it('clicking the view button navigates to the unified plugin view page', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([configFlowPluginType])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([viewsPluginInstance])
    const getViewSpy = vi.spyOn(apiClient.plugins, 'getView').mockResolvedValue({
      instanceId: viewsPluginInstance.id,
      viewId: 'status',
      label: 'Status',
      content: { componentKind: 'Markdown', payload: 'Online' },
    })

    const { router } = await renderApp({ path: '/app/admin/plugins' })

    await userEvent.click(await screen.findByRole('button', { name: /^status$/i }))

    await waitFor(
      () => {
        expect(router.state.location.pathname).toBe(
          `/app/admin/plugins/${viewsPluginInstance.id}/view/status`,
        )
      },
      { timeout: 10000 },
    )
    await waitFor(
      () => {
        expect(getViewSpy).toHaveBeenCalledWith(viewsPluginInstance.id, 'status', expect.anything())
      },
      { timeout: 10000 },
    )
  }, 20000)
})

describe('PluginsPage enable switch', () => {
  it('shows the state the server answered at once, and still shows it once the instance list is re-read', async () => {
    let releaseReread: () => void = () => {}
    const reread = new Promise<void>((resolve) => { releaseReread = resolve })
    let serverEnabled = false
    let reads = 0
    server.use(
      http.get('/api/plugins/types', () => HttpResponse.json([pluginTypeFixture])),
      http.get('/api/plugins/instances', async () => {
        reads += 1
        const answer = [{ ...pluginInstanceFixture, isEnabled: serverEnabled }]
        if (reads > 1) await reread
        return HttpResponse.json(answer)
      }),
      http.put(`/api/plugins/instances/${pluginInstanceFixture.id}/enabled`, () => {
        serverEnabled = true
        return HttpResponse.json({ ...pluginInstanceFixture, isEnabled: true })
      }),
    )

    await renderApp({ path: '/app/admin/plugins' })
    const toggle = await screen.findByRole('switch', { name: /enabled|disabled/i })
    expect(toggle).not.toBeChecked()

    await userEvent.click(toggle)

    await waitFor(() => expect(screen.getByRole('switch', { name: /enabled|disabled/i })).toBeChecked())
    releaseReread()
    await waitFor(() => expect(reads).toBe(2))
    await waitFor(() => expect(queryClient.isFetching({ queryKey: queryKeys.pluginInstances })).toBe(0))
    expect(screen.getByRole('switch', { name: /enabled|disabled/i })).toBeChecked()
  }, 20000)
})

describe('PluginsPage navigation invalidation', () => {
  it('invalidates the pluginNavigation query when an instance is enabled/disabled', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.plugins, 'setEnabled').mockResolvedValue({ ...pluginInstanceFixture, isEnabled: false })

    const invalidateSpy = vi.spyOn(queryClient, 'invalidateQueries')

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    const toggle = screen.getByRole('switch')
    await userEvent.click(toggle)
    await userEvent.click(await screen.findByRole('button', { name: 'Disable' }))

    await waitFor(() => {
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: queryKeys.pluginNavigation })
    })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: queryKeys.pluginInstances })
  }, 20000)

  it('invalidates the pluginNavigation query when a new instance is created', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([])
    const createSpy = vi
      .spyOn(apiClient.plugins, 'createInstance')
      .mockResolvedValue({ ...pluginInstanceFixture, id: 'new-instance-id' })

    const invalidateSpy = vi.spyOn(queryClient, 'invalidateQueries')

    await renderApp({ path: '/app/admin/plugins' })

    await userEvent.click(await screen.findByRole('tab', { name: /available plugins/i }))
    await userEvent.click(await screen.findByRole('button', { name: /add instance/i }))

    const displayName = await screen.findByLabelText(/display name/i)
    await userEvent.type(displayName, 'My New Bridge')
    await userEvent.click(screen.getByRole('button', { name: /create instance/i }))

    await waitFor(() => {
      expect(createSpy).toHaveBeenCalled()
    })
    await waitFor(() => {
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: queryKeys.pluginNavigation })
    })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: queryKeys.pluginInstances })
  }, 20000)

  it('delete confirm explains retained workload volumes + links to Retained data for a deployment-bearing plugin', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({
      instances: [
        {
          id: '99999999-9999-4999-8999-999999999999',
          pluginInstanceId: pluginInstanceFixture.id,
          pluginTypeId: pluginInstanceFixture.pluginTypeId,
          workloadId: 'main',
          provider: 'kubernetes',
          state: 'Healthy',
          stateReason: 'Running',
          stateMessage: null,
          observeOnly: false,
          restartCount: 0,
        },
      ],
      pluginHealth: [],
    } as Awaited<ReturnType<typeof apiClient.workloads.list>>)

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)

    expect(await screen.findByTestId('delete-retention-notice')).toBeInTheDocument()
    const link = await screen.findByTestId('delete-retained-data-link')
    expect(link).toHaveAttribute('href', expect.stringContaining('workload-orchestrator'))
  })

  it('delete confirm shows NO retention notice for a non-deployment plugin', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.workloads, 'list').mockResolvedValue({
      instances: [],
      pluginHealth: [],
    } as Awaited<ReturnType<typeof apiClient.workloads.list>>)

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)

    expect(await screen.findByText(/devices that come only from this plugin will be deleted/i)).toBeInTheDocument()
    await waitFor(() => {
      expect(screen.queryByTestId('delete-retained-data-link')).toBeNull()
    })
  })

  it.each([
    [{ notice: 'Also unpairs the bridge.', pluginNotRunning: false }, /^Also unpairs the bridge\.$/],
    [{ notice: null, pluginNotRunning: true }, /such as a pairing, it cannot undo it now/],
  ])('delete confirm tells what the plugin releases outside Reeve: %o', async (answer, text) => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.plugins, 'removalNotice').mockResolvedValue(answer)

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)

    expect(await screen.findByTestId('delete-release-notice')).toHaveTextContent(text)
  })

  it.each([
    ['failed', true],
    ['timed-out', true],
    ['released', false],
    ['nothing', false],
  ])('a delete whose plugin release ended as %s warns: %s', async (release, warns) => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    vi.spyOn(apiClient.plugins, 'deleteInstance').mockResolvedValue({ release })

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)
    await userEvent.click(await screen.findByRole('button', { name: /confirm delete/i }))

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: /confirm delete/i })).toBeNull()
    })
    expect(screen.queryAllByTestId('delete-not-released')).toHaveLength(warns ? 1 : 0)
  })

  it('delete confirm stays usable when the plugin gives no removal notice', async () => {
    vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
    vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([pluginInstanceFixture])
    const removalNotice = vi.spyOn(apiClient.plugins, 'removalNotice').mockRejectedValue(new Error('unavailable'))

    await renderApp({ path: '/app/admin/plugins' })

    await screen.findByText('My Zigbee Bridge')
    await clickInstanceMenuItem(/^delete$/i)

    await waitFor(() => {
      expect(removalNotice).toHaveBeenCalled()
    })
    expect(screen.getByRole('button', { name: /confirm delete/i })).toBeEnabled()
    expect(screen.queryByTestId('delete-release-notice')).toBeNull()
  })

  describe('an instance that is enabled but not yet running', () => {
    const starting = (overrides: Partial<PluginInstanceResponse> = {}) =>
      instanceFixture({ id: idA, displayName: 'Starting Bridge', healthStatus: 'Unknown', ...overrides })

    afterEach(() => {
      vi.useRealTimers()
    })

    async function renderWithFakeTimers() {
      vi.spyOn(apiClient.plugins, 'getTypes').mockResolvedValue([pluginTypeFixture])
      vi.useFakeTimers({ shouldAdvanceTime: true })
      await renderApp({ path: '/app/admin/plugins' })
      await screen.findByText('Starting Bridge')
    }

    it('refetches the list until the instance runs, then stops', async () => {
      const getInstances = vi.spyOn(apiClient.plugins, 'getInstances')
        .mockResolvedValueOnce([starting()])
        .mockResolvedValueOnce([starting()])
        .mockResolvedValue([starting({ healthStatus: 'Healthy' })])
      await renderWithFakeTimers()
      expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Unknown')

      await vi.advanceTimersByTimeAsync(2_100)
      await vi.advanceTimersByTimeAsync(2_100)
      await waitFor(() => expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Healthy'))

      const settledCalls = getInstances.mock.calls.length
      expect(settledCalls).toBeGreaterThanOrEqual(3)
      await vi.advanceTimersByTimeAsync(20_000)
      expect(getInstances.mock.calls).toHaveLength(settledCalls)
    })

    it('stops once the start has failed', async () => {
      const getInstances = vi.spyOn(apiClient.plugins, 'getInstances')
        .mockResolvedValueOnce([starting()])
        .mockResolvedValue([starting({ healthStatus: 'Faulted', healthMessage: 'boom' })])
      await renderWithFakeTimers()

      await vi.advanceTimersByTimeAsync(2_100)
      await waitFor(() => expect(screen.getByTestId('health-status-chip')).toHaveTextContent('Faulted'))

      const settledCalls = getInstances.mock.calls.length
      await vi.advanceTimersByTimeAsync(20_000)
      expect(getInstances.mock.calls).toHaveLength(settledCalls)
    })

    it('gives up on an instance that never starts after about 30 seconds', async () => {
      const getInstances = vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([starting()])
      await renderWithFakeTimers()

      await vi.advanceTimersByTimeAsync(40_000)
      const callsAtGiveUp = getInstances.mock.calls.length
      expect(callsAtGiveUp).toBeGreaterThan(5)
      await vi.advanceTimersByTimeAsync(20_000)
      expect(getInstances.mock.calls).toHaveLength(callsAtGiveUp)
    })

    it('polls again after a later enable of an instance that had been given up on', async () => {
      const getInstances = vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([starting()])
      vi.spyOn(apiClient.plugins, 'setEnabled').mockResolvedValue(starting())
      await renderWithFakeTimers()

      await vi.advanceTimersByTimeAsync(40_000)
      const callsAtGiveUp = getInstances.mock.calls.length
      await vi.advanceTimersByTimeAsync(10_000)
      expect(getInstances.mock.calls).toHaveLength(callsAtGiveUp)

      await userEvent.click(screen.getByRole('switch', { name: /enabled|disabled/i }))
      await userEvent.click(screen.getByRole('button', { name: 'Disable' }))
      await vi.advanceTimersByTimeAsync(10_000)
      expect(getInstances.mock.calls.length).toBeGreaterThan(callsAtGiveUp + 3)
    })

    it('does not poll a disabled instance or a running one', async () => {
      const getInstances = vi.spyOn(apiClient.plugins, 'getInstances').mockResolvedValue([
        starting({ isEnabled: false }),
        starting({ id: idB, displayName: 'Running Bridge', healthStatus: 'Healthy' }),
      ])
      await renderWithFakeTimers()

      const calls = getInstances.mock.calls.length
      await vi.advanceTimersByTimeAsync(10_000)
      expect(getInstances.mock.calls).toHaveLength(calls)
    })
  })
})
