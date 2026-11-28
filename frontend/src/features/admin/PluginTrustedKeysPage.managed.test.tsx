import { act, cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { ThemeProvider } from '@mui/material/styles'
import { PluginTrustedKeysPage } from './PluginTrustedKeysPage'
import { theme } from '../../lib/theme'
import { apiClient } from '../../lib/api'
import { featureKeys } from '../../contracts/featureKeys'
import { useAuthStore } from '../auth/authStore'
import type { TrustedSigningKey } from '../../contracts/generated/plugins'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

const KEY_A = 'cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8='
const FP_A = 'SHA256:ec63b8d4e789af9258bffab05315ed1e3b9c6c19887061bb67d8f56b252ba91a'

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    user: { permissions: ['integrations.manage'], features: { managedFeatures } },
  } as unknown as ReturnType<typeof useAuthStore.getState>)
}

function wrap() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <MemoryRouter><PluginTrustedKeysPage /></MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

function key(overrides: Partial<TrustedSigningKey> = {}): TrustedSigningKey {
  return {
    id: 'k1',
    publicKeyEd25519: KEY_A,
    publicKeyFingerprint: FP_A,
    signedByIdentifier: 'reeve',
    trustedByUserId: null,
    trustedAtUtc: null,
    note: null,
    isActive: true,
    source: 'config',
    ...overrides,
  }
}

describe('PluginTrustedKeysPage — managed by the deployment', () => {
  it('lists the declared keys with the shared notice and offers no way to change them', async () => {
    signIn([featureKeys.trustedKeys])
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([key(), key({ id: 'k2', isActive: false, signedByIdentifier: null, publicKeyFingerprint: 'SHA256:1111' })])

    wrap()

    expect(await screen.findByText(FP_A)).toBeInTheDocument()
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.getAllByText(/declared by the deployment/i)).toHaveLength(2)
    expect(screen.queryByRole('button', { name: /trust key/i })).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Public key (base64, Ed25519)')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /revoke/i })).not.toBeInTheDocument()
    expect(screen.queryByText(/1970/)).not.toBeInTheDocument()
    expect(screen.queryByText(/^by /)).not.toBeInTheDocument()
  })

  it('stays editable and shows no notice when the feature is not managed', async () => {
    signIn([])
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([key({ source: 'db', trustedByUserId: 'user-1', trustedAtUtc: '2026-07-31T12:00:00Z' })])

    wrap()

    expect(await screen.findByText(FP_A)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /trust key/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /^revoke$/i })).toBeEnabled()
    expect(screen.getByText(/by user-1/)).toBeInTheDocument()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })

  it('refetches the listing when the feature turns managed, so rows of the table are not shown as declared', async () => {
    signIn([])
    const list = vi.spyOn(apiClient.pluginTrustedKeys, 'list')
      .mockResolvedValueOnce([key({ source: 'db', trustedByUserId: 'user-1', trustedAtUtc: '2026-07-31T12:00:00Z', publicKeyFingerprint: 'SHA256:table-row' })])
      .mockResolvedValue([key({ publicKeyFingerprint: 'SHA256:declared-row' })])

    wrap()
    expect(await screen.findByText('SHA256:table-row')).toBeInTheDocument()

    act(() => { signIn([featureKeys.trustedKeys]) })

    expect(await screen.findByText('SHA256:declared-row')).toBeInTheDocument()
    expect(screen.queryByText('SHA256:table-row')).not.toBeInTheDocument()
    expect(list).toHaveBeenCalledTimes(2)
  })
})
