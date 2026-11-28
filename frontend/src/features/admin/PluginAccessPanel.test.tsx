import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { PluginAccessPanel } from './PluginAccessPanel'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { theme } from '../../lib/theme'
import { apiClient } from '../../lib/api'
import type { PluginPermissionsResponse } from '../../contracts/generated/plugins'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(<ThemeProvider theme={theme}><QueryClientProvider client={qc}>{ui}</QueryClientProvider></ThemeProvider>)
}

const PARTIAL: PluginPermissionsResponse = {
  repositoryId: 'r',
  pluginTypeId: 'acme',
  permissions: [
    { code: 'devices.read', requested: true, required: false, granted: true },
    { code: 'devices.control', requested: true, required: false, granted: false },
  ],
  deviceTypesRequested: ['Climate', 'Lock'],
  deviceTypesGranted: ['Climate'],
  allDeviceTypesGranted: false,
  missingRequiredCodes: [],
  hostsRequested: ['api.spotify.com', '*.spotify.com'],
  hostsGranted: ['api.spotify.com'],
  allHostsGranted: false,
}

const BASELINE: PluginPermissionsResponse = {
  repositoryId: 'r', pluginTypeId: 'acme',
  permissions: [], deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: true, missingRequiredCodes: [],
  hostsRequested: [], hostsGranted: [], allHostsGranted: false,
}

describe('PluginAccessPanel — requested permission rows', () => {
  it('shows Granted for a granted code and Denied for a requested-but-ungranted code', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)
    await waitFor(() => expect(screen.getByTestId('access-row-devices.read')).toBeInTheDocument())
    expect(screen.getByTestId('access-row-devices.read').textContent).toMatch(/granted/i)
    expect(screen.getByTestId('access-row-devices.control').textContent).toMatch(/denied/i)
  })

  it('shows baseline-only copy and All device types when nothing requested', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(BASELINE)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)
    await waitFor(() => expect(screen.getByTestId('access-baseline')).toBeInTheDocument())
    expect(screen.getByTestId('access-devtypes-all')).toBeInTheDocument()
  })
})

describe('PluginAccessPanel — management toggle + reload nudge', () => {
  it('toggling within requested and saving PUTs the reduced set and shows the reload nudge', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      ...PARTIAL,
      permissions: [
        { code: 'devices.read', requested: true, required: false, granted: true },
        { code: 'devices.control', requested: true, required: false, granted: true },
      ],
    })
    const putSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    const cb = (await screen.findByTestId('manage-toggle-devices.control')).querySelector('input')!
    await user.click(cb)
    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(putSpy).toHaveBeenCalled())
    expect(putSpy.mock.calls[0][1].grantedCodes).toEqual(['devices.read'])
    expect(putSpy.mock.calls[0][1].grantedDeviceTypes).toEqual(['Climate'])
    expect(await screen.findByTestId('access-reload-nudge')).toBeInTheDocument()
  })

  it('cannot grant beyond requested — no toggle exists for a non-requested code', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)
    await waitFor(() => expect(screen.getByTestId('access-row-devices.read')).toBeInTheDocument())
    expect(screen.queryByTestId('manage-toggle-oauth')).toBeNull()
  })

  it('toggling a host checkbox on and saving PUTs both the pre-granted and newly checked host', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    const putSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('manage-host-api.spotify.com')).toBeInTheDocument())

    const wildcardCb = screen.getByTestId('manage-host-*.spotify.com').querySelector('input')!
    expect(wildcardCb).not.toBeChecked()
    await user.click(wildcardCb)

    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(putSpy).toHaveBeenCalled())
    expect(putSpy.mock.calls[0][1].grantedHosts).toEqual(
      expect.arrayContaining(['api.spotify.com', '*.spotify.com'])
    )
    expect(putSpy.mock.calls[0][1].grantedHosts).toHaveLength(2)
  })

  it('save without any host toggle change sends the seeded hostsGranted set, never an empty array', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    const putSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('manage-host-api.spotify.com')).toBeInTheDocument())

    const devicesCb = screen.getByTestId('manage-toggle-devices.read').querySelector('input')!
    await user.click(devicesCb)
    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(putSpy).toHaveBeenCalled())
    expect(putSpy.mock.calls[0][1].grantedHosts).toEqual(['api.spotify.com'])
  })
})

describe('PluginAccessPanel — required missing', () => {
  it('renders a required-missing warning when missingRequiredCodes is non-empty', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      ...PARTIAL, missingRequiredCodes: ['devices.control'],
    })
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)
    expect(await screen.findByTestId('access-required-missing')).toBeInTheDocument()
  })

  it('names the missing permissions instead of predicting a health effect', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      ...PARTIAL, missingRequiredCodes: ['devices.control'],
    })
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    const alert = await screen.findByTestId('access-required-missing')
    expect(alert).toHaveTextContent(/cannot work without/i)
    expect(alert).not.toHaveTextContent(/unhealthy/i)
  })
})

describe('PluginAccessPanel — a required grant cannot be revoked', () => {
  const REQUIRED_GRANTED: PluginPermissionsResponse = {
    ...PARTIAL,
    permissions: [
      { code: 'devices.read', requested: true, required: false, granted: true },
      { code: 'devices.control', requested: true, required: true, granted: true },
    ],
    missingRequiredCodes: [],
  }

  it('disables the checkbox for a required code that is currently granted', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(REQUIRED_GRANTED)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    expect(await screen.findByLabelText('grant devices.control')).toBeDisabled()
    expect(screen.getByLabelText('grant devices.read')).not.toBeDisabled()
  })

  it('leaves the checkbox ENABLED for a required code that is already ungranted', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({
      ...REQUIRED_GRANTED,
      permissions: [
        { code: 'devices.read', requested: true, required: false, granted: true },
        { code: 'devices.control', requested: true, required: true, granted: false },
      ],
      missingRequiredCodes: ['devices.control'],
    })
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    expect(await screen.findByLabelText('grant devices.control')).not.toBeDisabled()
  })
})

const STAR_GRANTED: PluginPermissionsResponse = {
  repositoryId: 'r',
  pluginTypeId: 'notifications',
  permissions: [
    { code: 'users.push', requested: true, required: false, granted: true },
  ],
  deviceTypesRequested: [],
  deviceTypesGranted: [],
  allDeviceTypesGranted: true,
  missingRequiredCodes: [],
  hostsRequested: ['*'],
  hostsGranted: [],
  allHostsGranted: true,
}

describe('PluginAccessPanel — device-type restriction for all-types plugin', () => {
  const ALL_TYPES_WITH_CODE: PluginPermissionsResponse = {
    repositoryId: 'r',
    pluginTypeId: 'acme-subset',
    permissions: [
      { code: 'devices.read', requested: true, required: false, granted: true },
    ],
    deviceTypesRequested: [],
    deviceTypesGranted: [],
    allDeviceTypesGranted: true,
    missingRequiredCodes: [],
    hostsRequested: [],
    hostsGranted: [],
    allHostsGranted: false,
  }

  it('lets a manager restrict an all-types plugin to a chosen subset', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(ALL_TYPES_WITH_CODE)
    const updateSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(ALL_TYPES_WITH_CODE)
    wrap(<PluginAccessPanel pluginTypeId="acme-subset" canManage={true} />)

    await userEvent.click(await screen.findByTestId('access-devtype-restrict-toggle'))
    await userEvent.click(within(screen.getByTestId('access-devtype-restrict-row-Light')).getByRole('checkbox'))
    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(updateSpy).toHaveBeenCalled())
    expect(updateSpy).toHaveBeenCalledWith('acme-subset', expect.objectContaining({ grantedDeviceTypes: ['Light'] }))
  })

  it('reveals Save when a manager opens the restrict UI even with no other requested permissions', async () => {
    const user = setupUser()
    const ALL_TYPES_NO_CODE: PluginPermissionsResponse = {
      repositoryId: 'r', pluginTypeId: 'acme-no-code',
      permissions: [], deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: true,
      missingRequiredCodes: [], hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    }
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(ALL_TYPES_NO_CODE)
    const updateSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(ALL_TYPES_NO_CODE)
    wrap(<PluginAccessPanel pluginTypeId="acme-no-code" canManage={true} />)

    await screen.findByTestId('access-devtype-restrict-toggle')
    expect(screen.queryByTestId('access-save')).toBeNull()

    await user.click(screen.getByTestId('access-devtype-restrict-toggle'))
    await user.click(within(screen.getByTestId('access-devtype-restrict-row-Light')).getByRole('checkbox'))
    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(updateSpy).toHaveBeenCalled())
    expect(updateSpy).toHaveBeenCalledWith('acme-no-code', expect.objectContaining({ grantedDeviceTypes: ['Light'] }))
  })

  it('lets a manager un-restrict an already-narrowed all-types plugin back to all types', async () => {
    const user = setupUser()
    const NARROWED_NO_CODE: PluginPermissionsResponse = {
      repositoryId: 'r', pluginTypeId: 'acme-narrowed',
      permissions: [], deviceTypesRequested: [], deviceTypesGranted: ['Light'], allDeviceTypesGranted: false,
      missingRequiredCodes: [], hostsRequested: [], hostsGranted: [], allHostsGranted: false,
    }
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(NARROWED_NO_CODE)
    const updateSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(NARROWED_NO_CODE)
    wrap(<PluginAccessPanel pluginTypeId="acme-narrowed" canManage={true} />)

    await user.click(await screen.findByTestId('access-devtype-restrict-clear'))
    await user.click(screen.getByTestId('access-save'))
    await waitFor(() => expect(updateSpy).toHaveBeenCalled())
    expect(updateSpy).toHaveBeenCalledWith('acme-narrowed', expect.objectContaining({ grantedDeviceTypes: [] }))
  })
})

describe('PluginAccessPanel — allHostsGranted=true ("*"-granted plugin)', () => {
  it('renders the "*" host row as checked/granted (not denied) when allHostsGranted=true', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(STAR_GRANTED)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('manage-host-*')).toBeInTheDocument())
    const starCb = screen.getByTestId('manage-host-*').querySelector('input')!
    expect(starCb).toBeChecked()
  })

  it('saving without changing hosts PUTs grantedHosts: ["*"] — not [] — for an allHostsGranted plugin', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(STAR_GRANTED)
    const putSpy = vi.spyOn(apiClient.pluginPermissions, 'update').mockResolvedValue(STAR_GRANTED)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('manage-host-*')).toBeInTheDocument())

    const pushCb = screen.getByTestId('manage-toggle-users.push').querySelector('input')!
    await user.click(pushCb)
    await user.click(screen.getByTestId('access-save'))

    await waitFor(() => expect(putSpy).toHaveBeenCalled())
    expect(putSpy.mock.calls[0][1].grantedHosts).toEqual(['*'])
  })
})

describe('PluginAccessPanel — plugin-install switch', () => {
  const signIn = (pluginInstall: boolean) => useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], pluginInstall }),
  })

  it('shows the grants read-only with the notice while the switch is off', async () => {
    signIn(false)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('access-row-devices.read')).toBeInTheDocument())
    expect(screen.getByText('Switched off by the deployment')).toBeInTheDocument()
    expect(screen.queryByTestId('manage-toggle-devices.read')).not.toBeInTheDocument()
  })

  it('offers the management toggles while the switch is on', async () => {
    signIn(true)
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(PARTIAL)
    wrap(<PluginAccessPanel pluginTypeId="acme" canManage={true} />)

    await waitFor(() => expect(screen.getByTestId('manage-toggle-devices.read')).toBeInTheDocument())
    expect(screen.queryByText('Switched off by the deployment')).not.toBeInTheDocument()
  })
})
