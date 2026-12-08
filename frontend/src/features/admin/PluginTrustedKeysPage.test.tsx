import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { ThemeProvider } from '@mui/material/styles'
import { PluginTrustedKeysPage } from './PluginTrustedKeysPage'
import { theme } from '../../lib/theme'
import { apiClient } from '../../lib/api'
import { useAuthStore } from '../auth/authStore'
import type { TrustedSigningKey } from '../../contracts/generated/plugins'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

const KEY_A = btoa('A'.repeat(1952))
const FP_A = 'SHA256:ec63b8d4e789af9258bffab05315ed1e3b9c6c19887061bb67d8f56b252ba91a'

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
    publicKeyMlDsa65: KEY_A,
    publicKeyFingerprint: FP_A,
    signedByIdentifier: 'reeve',
    trustedByUserId: 'user-1',
    trustedAtUtc: '2026-07-31T12:00:00Z',
    note: 'confirmed on the release page',
    isActive: true,
    source: 'db',
    ...overrides,
  }
}

describe('PluginTrustedKeysPage', () => {
  beforeEach(() => {
    useAuthStore.setState({
      user: { permissions: ['integrations.manage'] },
    } as unknown as ReturnType<typeof useAuthStore.getState>)
  })

  it('refuses to render the surface without integrations.manage', () => {
    useAuthStore.setState({ user: { permissions: [] } } as unknown as ReturnType<typeof useAuthStore.getState>)
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([])

    wrap()

    expect(screen.getByRole('alert')).toHaveTextContent(/restricted/i)
  })

  it('shows the fingerprint and who trusted it', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([key()])

    wrap()

    expect(await screen.findByText(FP_A)).toBeInTheDocument()
    expect(screen.getByText(/by user-1/)).toBeInTheDocument()
    expect(screen.getByText('confirmed on the release page')).toBeInTheDocument()
  })

  it('marks the key the host ships with as built in, and lets the operator revoke it', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([
      key({ source: 'builtin', trustedByUserId: null, note: null }),
    ])
    const spy = vi.spyOn(apiClient.pluginTrustedKeys, 'revoke').mockResolvedValue(key({ isActive: false }))

    wrap()

    expect(await screen.findByText('Shipped with Reeve')).toBeInTheDocument()
    expect(screen.queryByText(/^by /)).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: /^revoke$/i }))
    await waitFor(() => expect(spy).toHaveBeenCalledWith('k1'))
  })

  it('rejects a malformed key before sending it', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([])
    const spy = vi.spyOn(apiClient.pluginTrustedKeys, 'trust')

    wrap()

    await userEvent.type(screen.getByLabelText('Public key (base64, ML-DSA-65)'), 'too-short')
    await userEvent.click(screen.getByRole('button', { name: /trust key/i }))

    expect(spy).not.toHaveBeenCalled()
    expect(screen.getByText(/2604 base64 characters/)).toBeInTheDocument()
  })

  it('trusts a key the operator pastes in', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([])
    const spy = vi.spyOn(apiClient.pluginTrustedKeys, 'trust').mockResolvedValue(key())

    wrap()

    await userEvent.click(screen.getByLabelText('Public key (base64, ML-DSA-65)'))
    await userEvent.paste(KEY_A)
    await userEvent.type(screen.getByLabelText('Signed by (optional label)'), 'reeve')
    await userEvent.click(screen.getByRole('button', { name: /trust key/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith({
      publicKeyMlDsa65: KEY_A,
      signedByIdentifier: 'reeve',
      note: null,
    }))
  })

  it('keeps a revoked key listed, without a revoke button', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([
      key({ isActive: false, revokedAtUtc: '2026-07-31T13:00:00Z', revokedByUserId: 'user-2' }),
    ])

    wrap()

    expect(await screen.findByText('Revoked')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^revoke$/i })).not.toBeInTheDocument()
    expect(screen.getByTestId('trusted-keys-count')).toHaveTextContent('0 active of 1 recorded')
  })

  it('revokes an active key', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([key()])
    const spy = vi.spyOn(apiClient.pluginTrustedKeys, 'revoke').mockResolvedValue(key({ isActive: false }))

    wrap()

    await userEvent.click(await screen.findByRole('button', { name: /^revoke$/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith('k1'))
  })

  it('explains what an empty list means', async () => {
    vi.spyOn(apiClient.pluginTrustedKeys, 'list').mockResolvedValue([])

    wrap()

    expect(await screen.findByTestId('trusted-keys-empty')).toHaveTextContent(/install as Unsigned/i)
  })
})
