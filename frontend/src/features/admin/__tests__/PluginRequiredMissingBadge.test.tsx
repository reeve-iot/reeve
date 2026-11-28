import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { PluginRequiredMissingBadge } from '../PluginRequiredMissingBadge'
import { theme } from '../../../lib/theme'
import { apiClient } from '../../../lib/api'
import type { PluginPermissionsResponse } from '../../../contracts/generated/plugins'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<ThemeProvider theme={theme}><QueryClientProvider client={qc}>{ui}</QueryClientProvider></ThemeProvider>)
}

const base: PluginPermissionsResponse = {
  instanceId: 'i', repositoryId: 'r', pluginTypeId: 'acme',
  permissions: [], deviceTypesRequested: [], deviceTypesGranted: [], allDeviceTypesGranted: true, missingRequiredCodes: [],
}

describe('PluginRequiredMissingBadge', () => {
  it('renders a badge when a required code is missing', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue({ ...base, missingRequiredCodes: ['devices.control'] })
    wrap(<PluginRequiredMissingBadge instanceId="i" />)
    expect(await screen.findByTestId('required-missing-badge')).toBeInTheDocument()
  })

  it('renders nothing when no required code is missing', async () => {
    vi.spyOn(apiClient.pluginPermissions, 'get').mockResolvedValue(base)
    const { container } = wrap(<PluginRequiredMissingBadge instanceId="i" />)
    await waitFor(() => expect(apiClient.pluginPermissions.get).toHaveBeenCalled())
    expect(screen.queryByTestId('required-missing-badge')).toBeNull()
    expect(container.querySelector('[data-testid="required-missing-badge"]')).toBeNull()
  })
})
