import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AppThemeProvider } from '../../lib/theme-provider'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { buildUser } from '../../test/fixtures'
import { statusResponse } from '../../test/systemFixtures'
import { PluginInstallDialog } from './PluginInstallDialog'

afterEach(cleanup)
beforeEach(() => {
  useAuthStore.getState().setAuthenticated(buildUser(['integrations.manage']))
})

function renderDialog(manifest: object) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <AppThemeProvider>
      <QueryClientProvider client={client}>
        <PluginInstallDialog
          open
          seedKey="p-1.0.0"
          repositoryId="22222222-2222-2222-2222-222222222222"
          version="1.0.0"
          manifestJson={JSON.stringify({ pluginTypeId: 'p', version: '1.0.0', displayName: 'P', ...manifest })}
          target={{ kind: 'install' }}
          onClose={() => {}}
        />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

describe('install dialog SDK floor', () => {
  it('shows the floor of a flat manifest beside the SDK this Reeve provides', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ sdkVersion: '1.7.2' }))))

    renderDialog({ minSdkVersion: '1.5.0' })

    expect(await screen.findByText(/1\.5\.0 \(this Reeve provides SDK 1\.7\.2\)/)).toBeInTheDocument()
  })

  it('shows the lowest floor across the builds of a list', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ sdkVersion: '1.7.2' }))))

    renderDialog({ builds: [{ minSdkVersion: '1.6.0' }, { minSdkVersion: '1.5.0' }] })

    expect(await screen.findByText(/1\.5\.0 \(this Reeve provides SDK 1\.7\.2\)/)).toBeInTheDocument()
  })

  it('shows the floor alone when the host SDK cannot be read', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json({ error: 'down' }, { status: 500 })))

    renderDialog({ minSdkVersion: '1.5.0' })

    expect(await screen.findByTestId('plugin-install-sdk-floor')).toHaveTextContent(/^1\.5\.0$/)
  })

  it('shows no floor row for a manifest that declares none', () => {
    renderDialog({})

    expect(screen.queryByText('Minimum Reeve SDK')).not.toBeInTheDocument()
  })
})
