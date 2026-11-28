import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { http, HttpResponse } from 'msw'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { setupUser } from '../../../test/userEvent'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { DevicePathField } from './DevicePathField'

afterEach(() => {
  cleanup()
  useAuthStore.setState({ status: 'unknown', user: null })
})

function signIn(privilegedInstall: boolean) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], privilegedInstall }),
  })
}

async function openDiscovery() {
  server.use(
    http.post('/api/workloads/device-discovery', () =>
      HttpResponse.json({ ok: true, acknowledged: false, ran: false, devices: [], message: null, disclosure: { code: 'host-dev', label: 'A helper reads /dev/serial/by-id.', severity: 'danger' } })),
  )
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  render(
    <AppThemeProvider>
      <QueryClientProvider client={qc}>
        <DevicePathField
          param={{ name: 'serialPort', displayName: 'Serial port', required: true }}
          value=""
          onChange={() => {}}
          provider="docker"
          nodeDevices={[]}
          slot={null}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
  const user = setupUser()
  await user.click(screen.getByTestId('device-discovery-start-serialPort'))
  await user.click(await screen.findByRole('checkbox'))
}

describe('DevicePathField with the privileged-install switch', () => {
  it('keeps the disclosure reachable but disables the run step and shows the notice while the switch is off', async () => {
    signIn(false)
    await openDiscovery()

    expect(await screen.findByTestId('device-discovery-disclosure-serialPort')).toHaveTextContent('/dev/serial/by-id')
    expect(await screen.findByTestId('device-discovery-run-serialPort')).toBeDisabled()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
  })

  it('enables the run step once acknowledged while the switch is on', async () => {
    signIn(true)
    await openDiscovery()

    expect(await screen.findByTestId('device-discovery-run-serialPort')).toBeEnabled()
    expect(screen.queryByText('Switched off by the deployment', { selector: 'p' })).not.toBeInTheDocument()
  })
})
