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
  it('leaves optional permissions unchecked and confirms only what the operator ticks', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    wrap(
      <PluginAdditionalAsksDialog
        open
        newPermissions={[{ code: 'cache', required: false }, { code: 'storage', required: false }]}
        newDeviceTypes={['MediaPlayer']}
        newHosts={[]}
        onConfirm={onConfirm}
        onClose={vi.fn()}
      />,
    )
    expect((screen.getByTestId('perm-row-cache').querySelector('input') as HTMLInputElement).checked).toBe(false)
    await user.click(screen.getByTestId('perm-row-storage').querySelector('input')!)
    await user.click(screen.getByTestId('additional-asks-confirm'))
    expect(onConfirm).toHaveBeenCalledWith({ grantedCodes: ['storage'], grantedDeviceTypes: ['MediaPlayer'], grantedHosts: [] })
  })
})

describe('PluginAdditionalAsksDialog — host axis', () => {
  it('pre-checks the new host asks and includes grantedHosts in the confirmed grant', async () => {
    const user = setupUser()
    const onConfirm = vi.fn()
    wrap(
      <PluginAdditionalAsksDialog open newPermissions={[]} newDeviceTypes={[]}
        newHosts={['api.spotify.com', '*.spotify.com']} onConfirm={onConfirm} onClose={vi.fn()} />,
    )
    expect((screen.getByTestId('host-row-api.spotify.com').querySelector('input') as HTMLInputElement).checked).toBe(true)
    await user.click(screen.getByTestId('host-row-*.spotify.com').querySelector('input')!)
    await user.click(screen.getByTestId('additional-asks-confirm'))
    expect(onConfirm).toHaveBeenCalledWith({ grantedCodes: [], grantedDeviceTypes: [], grantedHosts: ['api.spotify.com'] })
  })
})
