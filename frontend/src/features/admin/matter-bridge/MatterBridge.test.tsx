import { queryKeys } from '../../../lib/queryKeys'
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { MemoryRouter } from 'react-router-dom'
import { http, HttpResponse } from 'msw'
import { theme } from '../../../lib/theme'
import { apiClient } from '../../../lib/api'
import { useAuthStore } from '../../auth/authStore'
import { ApiError } from '../../../lib/http'
import { render as renderWithProviders } from '../../../test/render'
import { server } from '../../../test/server'
import { type MatterBridgeDevicesResponse, MatterBridgeErrorCodes } from '../../../contracts/matterBridgeContracts'
import type { MatterBridgeIdentityResponse, MatterBridgeStatusResponse } from '../../../contracts/generated/plugins'
import { MatterBridgeOverviewPage } from './MatterBridgeOverviewPage'
import { MatterBridgeDevicesPage } from './MatterBridgeDevicesPage'
import { MatterBridgeEcosystemsPage } from './MatterBridgeEcosystemsPage'
import { MatterBridgeSetupHelpPage } from './MatterBridgeSetupHelpPage'
import { changesFrom } from '../../../test/changes'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

beforeEach(() => {
  useAuthStore.setState({
    user: {
      id: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: ['integrations.manage'],
    },
    status: 'authenticated',
  })
  vi.spyOn(apiClient.matterBridge, 'getScenes').mockResolvedValue({ scenes: [] })
  server.use(
    http.get('/api/applications/types', () => HttpResponse.json([])),
    http.get('/api/applications', () =>
      HttpResponse.json([
        {
          id: '33333333-3333-3333-3333-333333333333',
          typeId: 'matter-bridge',
          displayName: 'Matter bridge',
          enabled: true,
          createdAtUtc: '2026-12-14T12:00:00+00:00',
          version: '1.4.0',
          deploymentJson: null,
          workloads: [],
        },
      ]),
    ),
  )
})

let qc: QueryClient

function wrap(ui: React.ReactElement) {
  qc = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter>{ui}</MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

const STATUS: MatterBridgeStatusResponse = {
  config: {
    enabled: true,
    instanceId: 'reeve-bridge',
    bridgeIdentityId: '00000000-0000-0000-0000-0000000000aa',
    exposeCoordinators: false,
  },
  healthStatus: 'ConfiguredNotChecked',
  healthMessage: null,
  lastSuccessfulCheckAtUtc: null,
  commissioning: {
    commissioned: true,
    windowOpen: false,
    vendorId: 0xfff1,
    productId: 0x8000,
    windowKind: null,
    qrCodePayload: null,
    manualPairingCode: null,
    windowExpiresAtUtc: null,
  },
  fabrics: [
    {
      fabricIndex: 1,
      rootVendorId: 0x1349,
      ecosystemName: 'Apple Home',
      nodeId: 'node-1',
      label: 'Living room hub',
    },
  ],
  preflight: [
    { key: 'bridge-identity', title: 'The bridge has an identity to act as', status: 'pass', detail: null, category: 'check' },
    { key: 'link-owner', title: 'The bridge link is active on a backend replica', status: 'fail', detail: 'No replica owns the link', category: 'check' },
    { key: 'ipv6', title: 'IPv6 present', status: 'manual', detail: 'fe80::1 found', category: 'deployment' },
    { key: 'firewall', title: 'UDP 5540/5353 allowed', status: 'manual', detail: 'Verify host firewall', category: 'deployment' },
  ],
}

const DEVICES: MatterBridgeDevicesResponse = {
  exposeAllCoordinators: false,
  devices: [
    {
      logicalDeviceId: '11111111-1111-1111-1111-111111111111',
      friendlyName: 'Living room lamp',
      deviceType: 'Light',
      roomName: 'Living room',
      isExposed: false,
      isCoordinator: false,
    },
    {
      logicalDeviceId: '22222222-2222-2222-2222-222222222222',
      friendlyName: 'Zigbee coordinator',
      deviceType: 'Coordinator',
      roomName: null,
      isExposed: true,
      isCoordinator: true,
    },
  ],
}

const IDENTITY: MatterBridgeIdentityResponse = {
  selectedBridgeIdentityId: '00000000-0000-0000-0000-0000000000aa',
  defaultBridgeIdentityId: '00000000-0000-0000-0000-0000000000aa',
  securityConsequence:
    'Every commissioned fabric can actuate every device visible to the bridge identity.',
  candidates: [
    {
      userId: '00000000-0000-0000-0000-0000000000aa',
      userName: 'admin',
      displayName: 'Admin',
      isBuiltInAdministrator: true,
    },
    {
      userId: '00000000-0000-0000-0000-0000000000bb',
      userName: 'alice',
      displayName: 'Alice',
      isBuiltInAdministrator: false,
    },
  ],
}

describe('MatterBridgeOverviewPage', () => {
  it('renders health, the pre-flight panel, and prefills the config form', async () => {
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    await waitFor(() => expect(screen.getByText('IPv6 present')).toBeInTheDocument())
    expect(screen.getByTestId('preflight-ipv6')).toHaveTextContent('manual')
    expect(screen.getByTestId('preflight-firewall')).toHaveTextContent('manual')
    expect(screen.getByTestId('preflight-link-owner')).toHaveTextContent('fail')
    expect(screen.getByLabelText('Instance ID')).toHaveValue('reeve-bridge')
    expect(screen.queryByLabelText('Broker password')).not.toBeInTheDocument()
  })

  it('shows the vendor and product ids the bridge reported, without a way to edit them', async () => {
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({
      ...STATUS,
      commissioning: { ...STATUS.commissioning!, vendorId: 0xfff2, productId: 0xab },
    })
    wrap(<MatterBridgeOverviewPage />)

    await waitFor(() => expect(screen.getByLabelText('Vendor ID')).toHaveValue('0xFFF2'))
    expect(screen.getByLabelText('Vendor ID')).toHaveAttribute('readonly')
    expect(screen.getByLabelText('Product ID')).toHaveValue('0x00AB')
    expect(screen.getByLabelText('Product ID')).toHaveAttribute('readonly')
  })

  it('keeps what is typed and offers to try again when a later status read fails', async () => {
    const user = setupUser()
    const status = vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)
    await user.type(await screen.findByLabelText('Instance ID'), '-typed')

    status.mockRejectedValue(new Error('The server did not answer'))
    await act(() => qc.refetchQueries({ queryKey: queryKeys.matterBridge.status }))

    expect(await screen.findByRole('button', { name: 'Try again' })).toBeInTheDocument()
    expect(screen.getByLabelText('Instance ID')).toHaveValue('reeve-bridge-typed')
  })

  it('shows the new ids once a later status answer carries them', async () => {
    vi.useFakeTimers()
    try {
      vi.spyOn(apiClient.matterBridge, 'getStatus')
        .mockResolvedValueOnce(STATUS)
        .mockResolvedValue({
          ...STATUS,
          commissioning: { ...STATUS.commissioning!, vendorId: 0xfff2, productId: 0x8005 },
        })
      wrap(<MatterBridgeOverviewPage />)
      await act(() => vi.advanceTimersByTimeAsync(0))
      expect(screen.getByLabelText('Vendor ID')).toHaveValue('0xFFF1')

      await act(() => vi.advanceTimersByTimeAsync(5_000))
      await act(() => vi.advanceTimersByTimeAsync(1))

      expect(screen.getByLabelText('Vendor ID')).toHaveValue('0xFFF2')
      expect(screen.getByLabelText('Product ID')).toHaveValue('0x8005')
    } finally {
      vi.useRealTimers()
    }
  })

  it('says the ids are not reported yet while the bridge has sent none', async () => {
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: null })
    wrap(<MatterBridgeOverviewPage />)

    await waitFor(() => expect(screen.getByLabelText('Vendor ID')).toHaveValue('Not reported yet'))
    expect(screen.getByLabelText('Product ID')).toHaveValue('Not reported yet')
  })

  it('labels an enabled bridge nothing has checked as Configured (not checked)', async () => {
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    expect(await screen.findByText('Configured (not checked)')).toBeInTheDocument()
    expect(screen.queryByText('ConfiguredNotChecked')).not.toBeInTheDocument()
  })

  it('splits readiness checks from the deployment checklist; the banner counts only check fails', async () => {
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    const deployPanel = await screen.findByTestId('matter-deployment-panel')
    const checksPanel = screen.getByTestId('matter-preflight-panel')

    expect(within(checksPanel).getByTestId('preflight-link-owner')).toBeInTheDocument()
    expect(within(checksPanel).getByTestId('preflight-bridge-identity')).toBeInTheDocument()
    expect(within(checksPanel).queryByTestId('preflight-ipv6')).not.toBeInTheDocument()
    expect(within(deployPanel).getByTestId('preflight-ipv6')).toBeInTheDocument()
    expect(within(deployPanel).getByTestId('preflight-firewall')).toBeInTheDocument()

    expect(within(checksPanel).getByText(/1 check is failing/i)).toBeInTheDocument()
    expect(within(deployPanel).queryByText(/failing/i)).not.toBeInTheDocument()
  })

  it('saving enable + config PUTs the config (WS session plane — no broker fields)', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    const putSpy = vi.spyOn(apiClient.matterBridge, 'updateConfig').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    await waitFor(() => expect(screen.getByLabelText('Instance ID')).toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /save bridge settings/i }))

    await waitFor(() => expect(putSpy).toHaveBeenCalledTimes(1))
    const payload = putSpy.mock.calls[0][0]
    expect(payload.enabled).toBe(true)
    expect(payload.instanceId).toBe('reeve-bridge')
    expect(payload).not.toHaveProperty('brokerHost')
    expect(payload).not.toHaveProperty('brokerPassword')
  })

  it('confirms a save from the save itself, and the confirmation leaves with the next edit', async () => {
    const user = setupUser()
    const saved = { ...STATUS, healthMessage: null }
    server.use(
      http.get('/api/integrations/matter-bridge', () => HttpResponse.json(saved)),
      http.put('/api/integrations/matter-bridge', () => HttpResponse.json(saved)),
    )
    wrap(<MatterBridgeOverviewPage />)

    await screen.findByLabelText('Instance ID')
    expect(screen.queryByText('Bridge settings saved.')).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /save bridge settings/i }))
    expect(await screen.findByText('Bridge settings saved.')).toBeInTheDocument()

    await user.type(screen.getByLabelText('Instance ID'), '-2')
    expect(screen.queryByText('Bridge settings saved.')).not.toBeInTheDocument()
  })
})

describe('MatterBridgeDevicesPage', () => {
  it('toggling a device exposure PUTs /devices/{id} with the new flag', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    const putSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceExposure').mockResolvedValue({
      ...DEVICES.devices[0],
      isExposed: true,
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    await user.click(screen.getByRole('switch', { name: 'Expose Living room lamp' }))

    await waitFor(() => expect(putSpy).toHaveBeenCalledTimes(1))
    expect(putSpy).toHaveBeenCalledWith('11111111-1111-1111-1111-111111111111', { isExposed: true })
  })

  it('editing the exported name PUTs it, and clearing it sends null', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, exportedName: 'Lamp' }, DEVICES.devices[1]!],
    })
    const nameSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceName').mockResolvedValue({
      ...DEVICES.devices[0]!,
      exportedName: 'Hall',
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    const field = screen.getByRole('textbox', { name: 'Name in Matter for Living room lamp' })
    expect(field).toHaveValue('Lamp')

    await user.clear(field)
    await user.type(field, 'Hall')
    await user.tab()

    await waitFor(() => expect(nameSpy).toHaveBeenCalledTimes(1))
    expect(nameSpy).toHaveBeenCalledWith('11111111-1111-1111-1111-111111111111', { exportedName: 'Hall' })

    await user.clear(field)
    await user.tab()
    await waitFor(() => expect(nameSpy).toHaveBeenCalledTimes(2))
    expect(nameSpy).toHaveBeenLastCalledWith('11111111-1111-1111-1111-111111111111', { exportedName: null })
  })

  it('leaving the exported name untouched does not PUT', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    const nameSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceName').mockResolvedValue(DEVICES.devices[0]!)
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    await user.click(screen.getByRole('textbox', { name: 'Name in Matter for Living room lamp' }))
    await user.tab()

    expect(nameSpy).not.toHaveBeenCalled()
  })

  it('a Switch row offers Light/Plug/Wall switch, a Sensor row does not, and picking one PUTs it', async () => {
    const user = setupUser()
    const base = DEVICES.devices[0]!
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [
        { ...base, logicalDeviceId: '33333333-3333-3333-3333-333333333333', friendlyName: 'Hall switch', deviceType: 'Switch' },
        { ...base, logicalDeviceId: '44444444-4444-4444-4444-444444444444', friendlyName: 'Hall sensor', deviceType: 'Sensor' },
      ],
    })
    const kindSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceOnOffKind').mockResolvedValue({
      ...base,
      deviceType: 'Switch',
      onOffKind: 'switch',
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Hall switch')).toBeInTheDocument())
    expect(screen.queryByRole('combobox', { name: 'Exported as for Hall sensor' })).not.toBeInTheDocument()
    const select = screen.getByRole('combobox', { name: 'Exported as for Hall switch' })
    expect(select).toHaveTextContent('Auto (Wall switch)')

    await user.click(select)
    expect(await screen.findByRole('option', { name: 'Light' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Plug' })).toBeInTheDocument()
    await user.click(screen.getByRole('option', { name: 'Wall switch' }))

    await waitFor(() => expect(kindSpy).toHaveBeenCalledTimes(1))
    expect(kindSpy).toHaveBeenCalledWith('33333333-3333-3333-3333-333333333333', { onOffKind: 'switch' })

    await user.click(screen.getByRole('combobox', { name: 'Exported as for Hall switch' }))
    await user.click(await screen.findByRole('option', { name: 'Plug' }))
    await waitFor(() => expect(kindSpy).toHaveBeenCalledTimes(2))
    expect(kindSpy).toHaveBeenLastCalledWith('33333333-3333-3333-3333-333333333333', { onOffKind: 'plug' })
  })

  it('picking Wall switch on an Outlet sends the switch kind', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, friendlyName: 'Desk plug', deviceType: 'Outlet' }],
    })
    const kindSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceOnOffKind').mockResolvedValue({
      ...DEVICES.devices[0]!,
      deviceType: 'Outlet',
      onOffKind: 'switch',
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Desk plug')).toBeInTheDocument())
    await user.click(screen.getByRole('combobox', { name: 'Exported as for Desk plug' }))
    await user.click(await screen.findByRole('option', { name: 'Wall switch' }))

    await waitFor(() => expect(kindSpy).toHaveBeenCalledWith('11111111-1111-1111-1111-111111111111', { onOffKind: 'switch' }))
  })

  it('choosing Auto on an overridden Outlet sends null', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, friendlyName: 'Desk plug', deviceType: 'Outlet', onOffKind: 'light' }],
    })
    const kindSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceOnOffKind').mockResolvedValue(DEVICES.devices[0]!)
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Desk plug')).toBeInTheDocument())
    const select = screen.getByRole('combobox', { name: 'Exported as for Desk plug' })
    expect(select).toHaveTextContent('Light')

    await user.click(select)
    await user.click(await screen.findByRole('option', { name: 'Auto (Plug)' }))

    await waitFor(() => expect(kindSpy).toHaveBeenCalledWith('11111111-1111-1111-1111-111111111111', { onOffKind: null }))
  })

  it('a Switch with an explicit light shows Light, not the default, and Auto sends null', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, friendlyName: 'Hall switch', deviceType: 'Switch', onOffKind: 'light' }],
    })
    const kindSpy = vi.spyOn(apiClient.matterBridge, 'setDeviceOnOffKind').mockResolvedValue(DEVICES.devices[0]!)
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Hall switch')).toBeInTheDocument())
    const select = screen.getByRole('combobox', { name: 'Exported as for Hall switch' })
    expect(select).toHaveTextContent('Light')
    expect(select).not.toHaveTextContent('Auto')

    await user.click(select)
    await user.click(await screen.findByRole('option', { name: 'Auto (Wall switch)' }))

    await waitFor(() => expect(kindSpy).toHaveBeenCalledWith('11111111-1111-1111-1111-111111111111', { onOffKind: null }))
  })

  it('Auto names the kind applied from Shows as, and a Shows as that moved since points at Resync', async () => {
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [
        { ...DEVICES.devices[0]!, logicalDeviceId: '33333333-3333-3333-3333-333333333333', friendlyName: 'Lamp socket', deviceType: 'Switch', autoOnOffKind: 'light', autoFollowsShowsAs: true },
        { ...DEVICES.devices[0]!, logicalDeviceId: '44444444-4444-4444-4444-444444444444', friendlyName: 'Pump', deviceType: 'Switch', autoOnOffKind: 'light', autoFollowsShowsAs: true, pendingAutoOnOffKind: 'plug' },
        { ...DEVICES.devices[0]!, logicalDeviceId: '55555555-5555-5555-5555-555555555555', friendlyName: 'Heater', deviceType: 'Outlet', onOffKind: 'switch', autoOnOffKind: 'plug', pendingAutoOnOffKind: 'light' },
      ],
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Lamp socket')).toBeInTheDocument())
    expect(screen.getByRole('combobox', { name: 'Exported as for Lamp socket' })).toHaveTextContent('Auto (Light, from Shows as)')
    expect(screen.getByTestId('matter-device-33333333-3333-3333-3333-333333333333')).not.toHaveTextContent('Resync to export')
    expect(screen.getByRole('combobox', { name: 'Exported as for Pump' })).toHaveTextContent('Auto (Light, from Shows as)')
    expect(screen.getByTestId('matter-device-44444444-4444-4444-4444-444444444444')).toHaveTextContent('Shows as changed · Resync to export as Plug')
    expect(screen.getByRole('combobox', { name: 'Exported as for Heater' })).toHaveTextContent('Wall switch')
    expect(screen.getByTestId('matter-device-55555555-5555-5555-5555-555555555555')).not.toHaveTextContent('Resync to export')
  })

  it('an override stays selectable and Auto in its menu names the Shows as result', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, friendlyName: 'Lamp socket', deviceType: 'Switch', onOffKind: 'switch', autoOnOffKind: 'light', autoFollowsShowsAs: true }],
    })
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Lamp socket')).toBeInTheDocument())
    await user.click(screen.getByRole('combobox', { name: 'Exported as for Lamp socket' }))

    expect(await screen.findByRole('option', { name: 'Auto (Light, from Shows as)' })).toBeInTheDocument()
  })

  it('a refused light/plug change shows its error', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue({
      ...DEVICES,
      devices: [{ ...DEVICES.devices[0]!, friendlyName: 'Hall switch', deviceType: 'Switch' }],
    })
    vi.spyOn(apiClient.matterBridge, 'setDeviceOnOffKind').mockRejectedValue(new Error('Only a Switch or an Outlet can be exported.'))
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Hall switch')).toBeInTheDocument())
    await user.click(screen.getByRole('combobox', { name: 'Exported as for Hall switch' }))
    await user.click(await screen.findByRole('option', { name: 'Plug' }))

    expect(await screen.findByText('Only a Switch or an Outlet can be exported.')).toBeInTheDocument()
  })

  it('resync action calls the resync endpoint', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    const resyncSpy = vi.spyOn(apiClient.matterBridge, 'resync').mockResolvedValue(undefined)
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /resync/i }))

    await waitFor(() => expect(resyncSpy).toHaveBeenCalledTimes(1))
  })

  it('a resync reloads the devices, so the kinds it applied show', async () => {
    const user = setupUser()
    const devicesSpy = vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    vi.spyOn(apiClient.matterBridge, 'resync').mockResolvedValue(undefined)
    wrap(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /resync/i }))

    await changesFrom(qc)('MatterExposure')
    await waitFor(() => expect(devicesSpy.mock.calls.length).toBeGreaterThan(1))
  })

  it('a resync refused because no replica holds the bridge link shows the server message', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    server.use(
      http.post('/api/integrations/matter-bridge/resync', () =>
        HttpResponse.json(
          { title: 'Bad Request', status: 400, detail: 'The Matter bridge is not connected to any replica.' },
          { status: 400 },
        ),
      ),
    )
    renderWithProviders(<MatterBridgeDevicesPage />)

    await waitFor(() => expect(screen.getByText('Living room lamp')).toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /resync/i }))

    expect(await screen.findByText('The Matter bridge is not connected to any replica.')).toBeInTheDocument()
  })
})

describe('MatterBridgeDevicesPage scenes section', () => {
  const MOVIE = '33333333-3333-3333-3333-333333333333'
  const AWAY = '44444444-4444-4444-4444-444444444444'

  it('lists scenes with their enabled state and toggling one PUTs the new flag', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    vi.spyOn(apiClient.matterBridge, 'getScenes').mockResolvedValue({
      scenes: [
        { sceneId: MOVIE, name: 'Movie night', isEnabled: true, isExposed: false },
        { sceneId: AWAY, name: 'Away', isEnabled: false, isExposed: true },
      ],
    })
    const putSpy = vi.spyOn(apiClient.matterBridge, 'setSceneExposure').mockResolvedValue({
      sceneId: MOVIE,
      name: 'Movie night',
      isEnabled: true,
      isExposed: true,
    })
    wrap(<MatterBridgeDevicesPage />)

    const movie = await screen.findByTestId(`matter-scene-${MOVIE}`)
    expect(screen.getByRole('switch', { name: 'Export scene Movie night' })).not.toBeChecked()
    expect(screen.getByRole('switch', { name: 'Export scene Away' })).toBeChecked()
    expect(within(screen.getByTestId(`matter-scene-${AWAY}`)).getByText('Disabled')).toBeInTheDocument()
    expect(within(movie).queryByText('Disabled')).not.toBeInTheDocument()

    await user.click(screen.getByRole('switch', { name: 'Export scene Movie night' }))

    await waitFor(() => expect(putSpy).toHaveBeenCalledTimes(1))
    expect(putSpy).toHaveBeenCalledWith(MOVIE, { isExposed: true })
  })

  it('shows an empty state when there are no scenes', async () => {
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    wrap(<MatterBridgeDevicesPage />)

    expect(await screen.findByText('No scenes')).toBeInTheDocument()
  })

  it('reports a refused toggle', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    vi.spyOn(apiClient.matterBridge, 'getScenes').mockResolvedValue({
      scenes: [{ sceneId: MOVIE, name: 'Movie night', isEnabled: true, isExposed: false }],
    })
    vi.spyOn(apiClient.matterBridge, 'setSceneExposure').mockRejectedValue(new Error('Scene not found'))
    wrap(<MatterBridgeDevicesPage />)

    await user.click(await screen.findByRole('switch', { name: 'Export scene Movie night' }))

    expect(await screen.findByText('Scene not found')).toBeInTheDocument()
  })
})

describe('MatterBridgeEcosystemsPage', () => {
  it('reveals the awaited fresh QR/manual code on open, then the NEW code on rotate', async () => {
    const user = setupUser()
    const noWindow = {
      commissioned: true,
      windowOpen: false,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: null,
      qrCodePayload: null,
      manualPairingCode: null,
      windowExpiresAtUtc: null,
    }
    const openWindow = {
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: 'ecm',
      qrCodePayload: 'MT:Y.K9042C00KA0648G00',
      manualPairingCode: '34970112332',
      windowExpiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
    }
    const rotatedWindow = {
      ...openWindow,
      qrCodePayload: 'MT:ROTATED.NEWCODE0001',
      manualPairingCode: '88877766655',
    }
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: noWindow })
    const openSpy = vi.spyOn(apiClient.matterBridge, 'openCommissioning').mockResolvedValue(openWindow)
    const rotateSpy = vi.spyOn(apiClient.matterBridge, 'rotateCode').mockResolvedValue(rotatedWindow)

    wrap(<MatterBridgeEcosystemsPage />)
    await waitFor(() => expect(screen.getByTestId('matter-commissioning-panel')).toBeInTheDocument())
    expect(screen.queryByTestId('matter-pairing-code')).toBeNull()

    await user.click(screen.getByRole('button', { name: /add an ecosystem/i }))
    await waitFor(() => expect(openSpy).toHaveBeenCalledTimes(1))

    await waitFor(() => expect(screen.getByTestId('matter-pairing-code')).toBeInTheDocument())
    let panel = within(screen.getByTestId('matter-pairing-code'))
    expect(panel.getByText('34970112332')).toBeInTheDocument()
    expect(panel.getByText('MT:Y.K9042C00KA0648G00')).toBeInTheDocument()
    expect(panel.getByLabelText('Matter pairing QR code').querySelector('svg')).toBeTruthy()

    await user.click(screen.getByRole('button', { name: /rotate code/i }))
    await waitFor(() => expect(rotateSpy).toHaveBeenCalledTimes(1))
    await waitFor(() => {
      panel = within(screen.getByTestId('matter-pairing-code'))
      expect(panel.getByText('88877766655')).toBeInTheDocument()
    })
    expect(within(screen.getByTestId('matter-pairing-code')).getByText('MT:ROTATED.NEWCODE0001')).toBeInTheDocument()
    expect(screen.queryByText('34970112332')).toBeNull()
  })

  it('unpair calls remove-fabric with the fabric index', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    const removeSpy = vi.spyOn(apiClient.matterBridge, 'removeFabric').mockResolvedValue(undefined)
    wrap(<MatterBridgeEcosystemsPage />)

    await waitFor(() => expect(screen.getByTestId('matter-fabric-1')).toBeInTheDocument())
    await user.click(within(screen.getByTestId('matter-fabric-1')).getByRole('button', { name: /unpair/i }))

    await waitFor(() => expect(removeSpy).toHaveBeenCalledTimes(1))
    expect(removeSpy).toHaveBeenCalledWith(1)
  })

  it('a failed rotate shows its own alert instead of silently doing nothing', async () => {
    const user = setupUser()
    const noWindow = {
      commissioned: true,
      windowOpen: false,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: null,
      qrCodePayload: null,
      manualPairingCode: null,
      windowExpiresAtUtc: null,
    }
    const openWindow = {
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: 'ecm',
      qrCodePayload: 'MT:Y.K9042C00KA0648G00',
      manualPairingCode: '34970112332',
      windowExpiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
    }
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: noWindow })
    vi.spyOn(apiClient.matterBridge, 'openCommissioning').mockResolvedValue(openWindow)
    vi.spyOn(apiClient.matterBridge, 'rotateCode').mockRejectedValue(
      new ApiError('The bridge did not confirm the rotate.', 504, MatterBridgeErrorCodes.Unconfirmed),
    )

    wrap(<MatterBridgeEcosystemsPage />)
    await waitFor(() => expect(screen.getByTestId('matter-commissioning-panel')).toBeInTheDocument())
    await user.click(screen.getByRole('button', { name: /add an ecosystem/i }))
    await waitFor(() => expect(screen.getByTestId('matter-pairing-code')).toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: /rotate code/i }))

    expect(await screen.findByText('The bridge did not confirm the rotate.')).toBeInTheDocument()
  })

  it('a 504 rotate hides the code the bridge never confirmed, and a later success brings a fresh one back', async () => {
    const user = setupUser()
    const staleWindow = {
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: 'ecm',
      qrCodePayload: 'MT:STALE.PROJECTION',
      manualPairingCode: '34970112332',
      windowExpiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
    }
    const freshWindow = {
      ...staleWindow,
      qrCodePayload: 'MT:FRESH.AFTER.RETRY',
      manualPairingCode: '99988877766',
    }
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: staleWindow })
    vi.spyOn(apiClient.matterBridge, 'rotateCode').mockRejectedValue(
      new ApiError('The bridge did not confirm the rotate.', 504, MatterBridgeErrorCodes.Unconfirmed),
    )
    const openSpy = vi
      .spyOn(apiClient.matterBridge, 'openCommissioning')
      .mockResolvedValue(freshWindow)

    wrap(<MatterBridgeEcosystemsPage />)
    await waitFor(() => expect(screen.getByTestId('matter-pairing-code')).toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: /rotate code/i }))

    expect(await screen.findByText('The bridge did not confirm the rotate.')).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByTestId('matter-pairing-code')).toBeNull())
    expect(screen.queryByText('34970112332')).toBeNull()

    await user.click(screen.getByRole('button', { name: /re-open pairing window/i }))
    await waitFor(() => expect(openSpy).toHaveBeenCalledTimes(1))
    await waitFor(() =>
      expect(within(screen.getByTestId('matter-pairing-code')).getByText('99988877766')).toBeInTheDocument(),
    )
  })

  it('a 503 after an unconfirmed rotate does not bring the unconfirmed code back', async () => {
    const user = setupUser()
    const staleWindow = {
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: 'ecm',
      qrCodePayload: 'MT:STALE.PROJECTION',
      manualPairingCode: '34970112332',
      windowExpiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
    }
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: staleWindow })
    vi.spyOn(apiClient.matterBridge, 'rotateCode')
      .mockRejectedValueOnce(
        new ApiError('The bridge did not confirm the rotate.', 504, MatterBridgeErrorCodes.Unconfirmed),
      )
      .mockRejectedValueOnce(
        new ApiError('The bridge link is busy. Try again.', 503, MatterBridgeErrorCodes.LinkBusy),
      )

    wrap(<MatterBridgeEcosystemsPage />)
    await waitFor(() => expect(screen.getByTestId('matter-pairing-code')).toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: /rotate code/i }))
    await waitFor(() => expect(screen.queryByTestId('matter-pairing-code')).toBeNull())

    await user.click(screen.getByRole('button', { name: /rotate code/i }))
    expect(await screen.findByText('The bridge link is busy. Try again.')).toBeInTheDocument()
    expect(screen.queryByTestId('matter-pairing-code')).toBeNull()
    expect(screen.queryByText('34970112332')).toBeNull()
  })

  it('an unconfirmed unpair refetches the status, because the fabric may already be gone', async () => {
    const user = setupUser()
    const statusSpy = vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.matterBridge, 'removeFabric').mockRejectedValue(
      new ApiError('The bridge did not confirm the removal.', 504, MatterBridgeErrorCodes.Unconfirmed),
    )
    wrap(<MatterBridgeEcosystemsPage />)

    await waitFor(() => expect(screen.getByTestId('matter-fabric-1')).toBeInTheDocument())
    const callsBefore = statusSpy.mock.calls.length
    await user.click(within(screen.getByTestId('matter-fabric-1')).getByRole('button', { name: /unpair/i }))

    expect(await screen.findByText('The bridge did not confirm the removal.')).toBeInTheDocument()
    await waitFor(() => expect(statusSpy.mock.calls.length).toBeGreaterThan(callsBefore))
  })

  it('a refused unpair reports it but leaves the cached fabric list alone, since nothing ran', async () => {
    const user = setupUser()
    const statusSpy = vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.matterBridge, 'removeFabric').mockRejectedValue(
      new ApiError('The link holder is busy.', 503, MatterBridgeErrorCodes.LinkBusy),
    )
    wrap(<MatterBridgeEcosystemsPage />)

    await waitFor(() => expect(screen.getByTestId('matter-fabric-1')).toBeInTheDocument())
    const callsBefore = statusSpy.mock.calls.length
    await user.click(within(screen.getByTestId('matter-fabric-1')).getByRole('button', { name: /unpair/i }))

    expect(await screen.findByText('The link holder is busy.')).toBeInTheDocument()
    expect(statusSpy.mock.calls).toHaveLength(callsBefore)
  })
})

describe('MatterBridgeSetupHelpPage', () => {
  it('shows the accepted security consequence and saves a new bridge identity', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.matterBridge, 'getIdentity').mockResolvedValue(IDENTITY)
    const putSpy = vi.spyOn(apiClient.matterBridge, 'updateIdentity').mockResolvedValue({
      ...IDENTITY,
      selectedBridgeIdentityId: '00000000-0000-0000-0000-0000000000bb',
    })
    wrap(<MatterBridgeSetupHelpPage />)

    await waitFor(() => expect(screen.getByTestId('matter-security-consequence')).toBeInTheDocument())
    expect(screen.getByTestId('matter-security-consequence')).toHaveTextContent(
      /every commissioned fabric can actuate every device/i,
    )

    expect(screen.getByRole('button', { name: /save bridge identity/i })).toBeDisabled()

    await user.click(screen.getByRole('combobox', { name: /bridge identity/i }))
    await user.click(await screen.findByRole('option', { name: /Alice \(alice\)/i }))

    const saveButton = screen.getByRole('button', { name: /save bridge identity/i })
    await waitFor(() => expect(saveButton).toBeEnabled())
    await user.click(saveButton)

    await waitFor(() => expect(putSpy).toHaveBeenCalledTimes(1))
    expect(putSpy).toHaveBeenCalledWith({ bridgeIdentityId: '00000000-0000-0000-0000-0000000000bb' })
  })
})

describe('The Matter bridge pages under the capability switches', () => {
  function switchOff(capability: 'matterPairing' | 'workloadOperations') {
    const user = useAuthStore.getState().user!
    useAuthStore.setState({ user: { ...user, features: { matterBridge: true, managedFeatures: [], [capability]: false } } })
  }
  const openWindow = {
    ...STATUS.commissioning!,
    windowOpen: true,
    qrCodePayload: 'MT:Y.K9042C00KA0648G00',
    manualPairingCode: '34970112332',
    windowExpiresAtUtc: new Date(Date.now() + 180_000).toISOString(),
  }

  it('does not save the bridge settings while matterPairing is off', async () => {
    switchOff('matterPairing')
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    expect(await screen.findByLabelText('Instance ID')).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: 'Enable Matter bridge' })).toBeDisabled()
    const save = screen.getByRole('button', { name: 'Save bridge settings' })
    expect(save).toBeDisabled()
    expect(save).toHaveAttribute('title', 'Switched off by the deployment')
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('saves the bridge settings while only workloadOperations is off', async () => {
    switchOff('workloadOperations')
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    wrap(<MatterBridgeOverviewPage />)

    expect(await screen.findByLabelText('Instance ID')).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Save bridge settings' })).toBeEnabled()
  })

  it('does not change the identity while matterPairing is off', async () => {
    switchOff('matterPairing')
    vi.spyOn(apiClient.matterBridge, 'getIdentity').mockResolvedValue(IDENTITY)
    wrap(<MatterBridgeSetupHelpPage />)

    await screen.findByTestId('matter-security-consequence')
    expect(screen.getByRole('combobox', { name: /bridge identity/i })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: /save bridge identity/i })).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('neither opens pairing, rotates the code nor unpairs while matterPairing is off', async () => {
    switchOff('matterPairing')
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: openWindow })
    wrap(<MatterBridgeEcosystemsPage />)

    await screen.findByTestId('matter-fabric-1')
    for (const name of [/re-open pairing window/i, /rotate code/i, /unpair/i]) {
      expect(screen.getByRole('button', { name })).toBeDisabled()
      expect(screen.getByRole('button', { name })).toHaveAttribute('title', 'Switched off by the deployment')
    }
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('opens pairing, rotates and unpairs while only workloadOperations is off', async () => {
    switchOff('workloadOperations')
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue({ ...STATUS, commissioning: openWindow })
    wrap(<MatterBridgeEcosystemsPage />)

    await screen.findByTestId('matter-fabric-1')
    for (const name of [/re-open pairing window/i, /rotate code/i, /unpair/i]) {
      expect(screen.getByRole('button', { name })).toBeEnabled()
    }
  })

  it('keeps device exposure and resync enabled while matterPairing is off', async () => {
    switchOff('matterPairing')
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
    wrap(<MatterBridgeDevicesPage />)

    expect(await screen.findByRole('button', { name: /resync/i })).toBeEnabled()
    for (const toggle of await screen.findAllByRole('switch')) expect(toggle).toBeEnabled()
  })
})

describe('the bridge pages for a user who only views integrations', () => {
  beforeEach(() => {
    useAuthStore.setState((state) => ({ user: { ...state.user!, permissions: ['integrations.view'] } }))
    vi.spyOn(apiClient.matterBridge, 'getStatus').mockResolvedValue(STATUS)
    vi.spyOn(apiClient.matterBridge, 'getDevices').mockResolvedValue(DEVICES)
  })

  it('shows the configuration locked and without a save button', async () => {
    wrap(<MatterBridgeOverviewPage />)

    expect(await screen.findByLabelText('Instance ID')).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: /enable matter bridge/i })).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: /expose coordinators/i })).toBeDisabled()
    expect(screen.queryByRole('button', { name: /save/i })).not.toBeInTheDocument()
  })

  it('lists devices without a way to expose or resync them', async () => {
    wrap(<MatterBridgeDevicesPage />)

    expect(await screen.findByText('Living room lamp')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /resync/i })).not.toBeInTheDocument()
    for (const toggle of screen.getAllByRole('switch')) expect(toggle).toBeDisabled()
  })

  it('lists ecosystems without pairing or unpairing', async () => {
    wrap(<MatterBridgeEcosystemsPage />)

    expect(await screen.findByText('Living room hub')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add an ecosystem|unpair/i })).not.toBeInTheDocument()
  })

  it('shows the setup help without asking for the bridge identity', async () => {
    const getIdentity = vi.spyOn(apiClient.matterBridge, 'getIdentity')
    wrap(<MatterBridgeSetupHelpPage />)

    expect((await screen.findAllByText(/pairing/i)).length).toBeGreaterThan(0)
    expect(getIdentity).not.toHaveBeenCalled()
    expect(screen.queryByText('Bridge identity')).not.toBeInTheDocument()
  })
})
