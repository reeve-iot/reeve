import { cleanup, render, screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@mui/material/styles'
import { PluginAdditionalAsksDialog } from './PluginAdditionalAsksDialog'
import { theme } from '../../lib/theme'

afterEach(() => cleanup())

function wrap(ui: React.ReactElement) {
  return render(<ThemeProvider theme={theme}>{ui}</ThemeProvider>)
}

describe('PluginAdditionalAsksDialog (UPD escalation)', () => {
  it('leaves optional asks unchecked, locks required ones and confirms what the operator ticks', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    wrap(
      <PluginAdditionalAsksDialog
        open
        newPermissions={[{ code: 'cache', required: false }, { code: 'storage', required: false }, { code: 'devices.read', required: true }]}
        newDeviceTypes={['MediaPlayer']}
        newHosts={[]}
        onConfirm={onConfirm}
        onClose={vi.fn()}
      />,
    )
    expect((screen.getByTestId('perm-row-cache').querySelector('input') as HTMLInputElement).checked).toBe(false)
    expect((screen.getByTestId('perm-row-devices.read').querySelector('input') as HTMLInputElement).checked).toBe(true)
    await user.click(screen.getByTestId('perm-row-storage').querySelector('input')!)
    await user.click(screen.getByTestId('additional-asks-confirm'))
    expect(onConfirm).toHaveBeenCalledWith({ grantedCodes: ['devices.read', 'storage'], grantedDeviceTypes: [], grantedHosts: [] })
  })
})

describe('PluginAdditionalAsksDialog — host axis', () => {
  it('leaves new host asks unchecked and includes the ticked ones in the confirmed grant', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    wrap(
      <PluginAdditionalAsksDialog open newPermissions={[]} newDeviceTypes={[]}
        newHosts={['api.spotify.com', '*.spotify.com']} onConfirm={onConfirm} onClose={vi.fn()} />,
    )
    expect((screen.getByTestId('host-row-api.spotify.com').querySelector('input') as HTMLInputElement).checked).toBe(false)
    await user.click(screen.getByTestId('host-row-api.spotify.com').querySelector('input')!)
    await user.click(screen.getByTestId('additional-asks-confirm'))
    expect(onConfirm).toHaveBeenCalledWith({ grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] })
  })
})

describe('PluginAdditionalAsksDialog — reopening', () => {
  it('starts every optional, device type and host ask unticked again when reopened', async () => {
    const user = setupUser()
    const props = {
      newPermissions: [{ code: 'cache', required: false }, { code: 'devices.read', required: true }],
      newDeviceTypes: ['MediaPlayer'],
      newHosts: ['api.spotify.com'],
      onConfirm: vi.fn(),
      onClose: vi.fn(),
    }
    const view = wrap(<PluginAdditionalAsksDialog open {...props} />)
    await user.click(screen.getByTestId('perm-row-cache').querySelector('input')!)
    await user.click(screen.getByTestId('host-row-api.spotify.com').querySelector('input')!)
    view.rerender(<ThemeProvider theme={theme}><PluginAdditionalAsksDialog open={false} {...props} /></ThemeProvider>)
    view.rerender(<ThemeProvider theme={theme}><PluginAdditionalAsksDialog open {...props} /></ThemeProvider>)

    expect((screen.getByTestId('perm-row-cache').querySelector('input') as HTMLInputElement).checked).toBe(false)
    expect((screen.getByTestId('perm-row-devices.read').querySelector('input') as HTMLInputElement).checked).toBe(true)
    expect((screen.getByTestId('host-row-api.spotify.com').querySelector('input') as HTMLInputElement).checked).toBe(false)
    await user.click(screen.getByTestId('additional-asks-confirm'))
    expect(props.onConfirm).toHaveBeenCalledWith({ grantedCodes: ['devices.read'], grantedDeviceTypes: [], grantedHosts: [] })
  })
})
