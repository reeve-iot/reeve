import { cleanup, render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import { theme } from '../../lib/theme'
import type { RequestedPermission } from '../../contracts/generated/plugins'

afterEach(() => cleanup())

function wrap(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

const REQUESTED: RequestedPermission[] = [
  { code: 'devices.control', required: true },
  { code: 'http.outbound', required: false },
]

describe('PluginPermissionConsent — rows', () => {
  it('renders one row per requested code with a human label and risk chip', () => {
    wrap(
      <PluginPermissionConsent
        requestedPermissions={REQUESTED}
        requestedDeviceTypes={[]}
        requestedHosts={[]}
        checkedCodes={['devices.control', 'http.outbound']}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(screen.getByTestId('perm-row-devices.control')).toBeInTheDocument()
    expect(screen.getByTestId('perm-row-http.outbound')).toBeInTheDocument()
    expect(screen.getByText('Control other plugins’ devices')).toBeInTheDocument()
    expect(screen.getByTestId('perm-row-devices.control').textContent).toMatch(/high/i)
  })

  it('deduplicates duplicate requested codes to a single row', () => {
    wrap(
      <PluginPermissionConsent
        requestedPermissions={[
          { code: 'cache', required: false },
          { code: 'cache', required: false },
        ]}
        requestedDeviceTypes={[]}
        requestedHosts={[]}
        checkedCodes={['cache']}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(screen.getAllByTestId('perm-row-cache')).toHaveLength(1)
  })

  it('shows the no-special-permissions state when nothing is requested', () => {
    wrap(
      <PluginPermissionConsent
        requestedPermissions={[]}
        requestedDeviceTypes={[]}
        requestedHosts={[]}
        checkedCodes={[]}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(screen.getByTestId('perm-none')).toBeInTheDocument()
    expect(screen.getByText(/no special permissions requested/i)).toBeInTheDocument()
  })
})

describe('PluginPermissionConsent — required warning', () => {
  it('shows a strong warning under a required code that is unchecked, and none for an unchecked optional', () => {
    wrap(
      <PluginPermissionConsent
        lockRequired={false}
        requestedPermissions={REQUESTED}
        requestedDeviceTypes={[]}
        requestedHosts={[]}
        checkedCodes={['http.outbound']}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(screen.getByTestId('perm-required-warning-devices.control')).toBeInTheDocument()
    expect(screen.queryByTestId('perm-required-warning-http.outbound')).toBeNull()
  })

  it('by DEFAULT locks a required code on and reconciles the parent state that omitted it', () => {
    const onChangeCodes = vi.fn()
    wrap(
      <PluginPermissionConsent
        requestedPermissions={REQUESTED}
        requestedDeviceTypes={[]}
        requestedHosts={[]}
        checkedCodes={['http.outbound']}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        onChangeCodes={onChangeCodes}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(onChangeCodes).toHaveBeenCalledWith(expect.arrayContaining(['devices.control']))
    expect(screen.queryByTestId('perm-required-warning-devices.control')).toBeNull()
  })
})

describe('PluginPermissionConsent — device types', () => {
  it('renders a deduped row per device type and an "all types" note when empty', () => {
    const { rerender } = wrap(
      <PluginPermissionConsent
        requestedPermissions={[{ code: 'devices.read', required: false }]}
        requestedDeviceTypes={['Climate', 'Lock', 'Lock']}
        requestedHosts={[]}
        checkedCodes={['devices.read']}
        checkedDeviceTypes={['Climate', 'Lock']}
        checkedHosts={[]}
        onChangeCodes={vi.fn()}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    expect(screen.getAllByTestId('devtype-row-Lock')).toHaveLength(1)
    expect(screen.getByTestId('devtype-row-Climate')).toBeInTheDocument()

    rerender(
      <ThemeProvider theme={theme}>
        <PluginPermissionConsent
          requestedPermissions={[{ code: 'devices.read', required: false }]}
          requestedDeviceTypes={[]}
          requestedHosts={[]}
          checkedCodes={['devices.read']}
          checkedDeviceTypes={[]}
          checkedHosts={[]}
          onChangeCodes={vi.fn()}
          onChangeDeviceTypes={vi.fn()}
          onChangeHosts={vi.fn()}
        />
      </ThemeProvider>,
    )
    expect(screen.getByTestId('devtype-all')).toBeInTheDocument()
    expect(screen.getByText(/all device types/i)).toBeInTheDocument()
  })
})

describe('PluginPermissionConsent — interaction', () => {
  it('unchecking a code calls onChangeCodes without that code (uncheck reduces)', async () => {
    const user = setupUser()
    const onChangeCodes = vi.fn()
    wrap(
      <PluginPermissionConsent
        requestedPermissions={REQUESTED}
        requestedDeviceTypes={[]}
        checkedCodes={['devices.control', 'http.outbound']}
        checkedDeviceTypes={[]}
        checkedHosts={[]}
        requestedHosts={[]}
        onChangeCodes={onChangeCodes}
        onChangeDeviceTypes={vi.fn()}
        onChangeHosts={vi.fn()}
      />,
    )
    const cb = screen
      .getByTestId('perm-row-http.outbound')
      .querySelector('input[type="checkbox"]')!
    await user.click(cb)
    expect(onChangeCodes).toHaveBeenCalledWith(['devices.control'])
  })
})

describe('PluginPermissionConsent — network access', () => {
  it('renders one Network access row per requested host token with a "Connects to" explainer', () => {
    wrap(
      <PluginPermissionConsent
        requestedPermissions={[{ code: 'http.outbound', required: false }]}
        requestedDeviceTypes={[]} requestedHosts={['api.spotify.com', '*.spotify.com']}
        checkedCodes={['http.outbound']} checkedDeviceTypes={[]} checkedHosts={['api.spotify.com', '*.spotify.com']}
        onChangeCodes={vi.fn()} onChangeDeviceTypes={vi.fn()} onChangeHosts={vi.fn()} />,
    )
    expect(screen.getByText('Network access')).toBeInTheDocument()
    expect(screen.getByTestId('host-row-api.spotify.com')).toBeInTheDocument()
    expect(screen.getByTestId('host-row-*.spotify.com')).toBeInTheDocument()
    expect(screen.getByText('Connects to api.spotify.com')).toBeInTheDocument()
  })

  it('renders the lone "*" sentinel as "Any external host" with an any-host chip', () => {
    wrap(
      <PluginPermissionConsent
        requestedPermissions={[{ code: 'http.outbound', required: false }]}
        requestedDeviceTypes={[]} requestedHosts={['*']}
        checkedCodes={['http.outbound']} checkedDeviceTypes={[]} checkedHosts={['*']}
        onChangeCodes={vi.fn()} onChangeDeviceTypes={vi.fn()} onChangeHosts={vi.fn()} />,
    )
    const row = screen.getByTestId('host-row-*')
    expect(screen.getByText('Any external host')).toBeInTheDocument()
    expect(row.textContent).toMatch(/any host/i)
  })

  it('unchecking a host calls onChangeHosts without that host', async () => {
    const user = setupUser()
    const onChangeHosts = vi.fn()
    wrap(
      <PluginPermissionConsent
        requestedPermissions={[{ code: 'http.outbound', required: false }]}
        requestedDeviceTypes={[]} requestedHosts={['api.spotify.com', '*.spotify.com']}
        checkedCodes={['http.outbound']} checkedDeviceTypes={[]} checkedHosts={['api.spotify.com', '*.spotify.com']}
        onChangeCodes={vi.fn()} onChangeDeviceTypes={vi.fn()} onChangeHosts={onChangeHosts} />,
    )
    await user.click(screen.getByTestId('host-row-*.spotify.com').querySelector('input[type="checkbox"]')!)
    expect(onChangeHosts).toHaveBeenCalledWith(['api.spotify.com'])
  })
})

describe('PluginPermissionConsent — allowDeviceTypeRestriction', () => {
  it('lets the operator restrict an all-types plugin to a chosen subset', async () => {
    const onChangeDeviceTypes = vi.fn()
    render(
      <PluginPermissionConsent
        requestedPermissions={[]} requestedDeviceTypes={[]} requestedHosts={[]}
        checkedCodes={[]} checkedDeviceTypes={[]} checkedHosts={[]}
        onChangeCodes={() => {}} onChangeDeviceTypes={onChangeDeviceTypes} onChangeHosts={() => {}}
        allowDeviceTypeRestriction restrictableDeviceTypes={['Light', 'Sensor']}
      />,
    )
    await userEvent.click(screen.getByTestId('devtype-restrict-toggle'))
    await userEvent.click(within(screen.getByTestId('devtype-restrict-row-Light')).getByRole('checkbox'))
    expect(onChangeDeviceTypes).toHaveBeenCalledWith(['Light'])
  })
})

describe('PluginPermissionConsent — lockRequired', () => {
  it('locks required rows checked when lockRequired is set', () => {
    render(
      <PluginPermissionConsent
        requestedPermissions={[{ code: 'http.outbound', required: true }]}
        requestedDeviceTypes={[]} requestedHosts={[]}
        checkedCodes={['http.outbound']} checkedDeviceTypes={[]} checkedHosts={[]}
        onChangeCodes={() => {}} onChangeDeviceTypes={() => {}} onChangeHosts={() => {}}
        lockRequired
      />,
    )
    const checkbox = within(screen.getByTestId('perm-row-http.outbound')).getByRole('checkbox')
    expect(checkbox).toBeChecked()
    expect(checkbox).toBeDisabled()
    expect(screen.queryByTestId('perm-required-warning-http.outbound')).not.toBeInTheDocument()
  })
})
