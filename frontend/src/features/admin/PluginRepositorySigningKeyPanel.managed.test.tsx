import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { PluginRepositorySigningKeyPanel } from './PluginRepositorySigningKeyPanel'
import { theme } from '../../lib/theme'
import { featureKeys } from '../../contracts/featureKeys'
import { useAuthStore } from '../auth/authStore'
import type { PluginRepository } from '../../contracts/generated/plugins'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    user: { permissions: ['integrations.manage'], features: { managedFeatures } },
  } as unknown as ReturnType<typeof useAuthStore.getState>)
}

function wrap(repo: PluginRepository) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={qc}>
        <PluginRepositorySigningKeyPanel repo={repo} onChanged={() => {}} />
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

const proposed: PluginRepository = {
  id: 'repo-1',
  slug: 'registry.example/reeve-plugin-matter',
  displayName: 'Matter',
  isEnabled: true,
  provider: 'Oci',
  createdByUserId: 'u',
  createdAtUtc: '2026-01-01T00:00:00Z',
  signingKeyState: 'Proposed',
  proposedPublicKeyEd25519: 'cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=',
  proposedPublicKeyFingerprint: 'SHA256:ec63',
  proposedPublicKeyIsTrusted: false,
}

describe('PluginRepositorySigningKeyPanel — trusted keys managed by the deployment', () => {
  it('hides accepting an index proposal but keeps replacing the pinned key', () => {
    signIn([featureKeys.trustedKeys])

    wrap(proposed)

    expect(screen.queryByRole('button', { name: /trust this key/i })).not.toBeInTheDocument()
    expect(screen.getByText(/cannot be added here/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /save key/i })).toBeEnabled()
  })

  it('offers accepting the proposal when the trusted keys are not managed', () => {
    signIn([])

    wrap(proposed)

    expect(screen.getByRole('button', { name: /trust this key/i })).toBeEnabled()
    expect(screen.queryByText(/cannot be added here/i)).not.toBeInTheDocument()
  })
})
