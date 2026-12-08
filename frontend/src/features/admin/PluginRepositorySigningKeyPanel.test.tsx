import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { PluginRepositorySigningKeyPanel } from './PluginRepositorySigningKeyPanel'
import { validateSigningKey } from './pluginSigningKey'
import { theme } from '../../lib/theme'
import { apiClient } from '../../lib/api'
import type { PluginRepository } from '../../contracts/generated/plugins'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

function wrap(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(<ThemeProvider theme={theme}><QueryClientProvider client={qc}>{ui}</QueryClientProvider></ThemeProvider>)
}

const KEY_A = btoa('A'.repeat(1952))
const KEY_B = btoa('B'.repeat(1952))
const FP_A = 'SHA256:ec63b8d4e789af9258bffab05315ed1e3b9c6c19887061bb67d8f56b252ba91a'
const FP_B = 'SHA256:1111111111111111111111111111111111111111111111111111111111111111'

function repo(overrides: Partial<PluginRepository> = {}): PluginRepository {
  return {
    id: 'repo-1',
    slug: 'registry.example/reeve-plugin-matter',
    displayName: 'Matter',
    isEnabled: true,
    provider: 'Oci',
    createdByUserId: 'u',
    createdAtUtc: '2026-01-01T00:00:00Z',
    signingKeyState: 'NotConfigured',
    ...overrides,
  }
}

describe('validateSigningKey', () => {
  it('accepts a well-formed 32-byte key', () => {
    expect(validateSigningKey(KEY_A)).toBeNull()
    expect(validateSigningKey(`  ${KEY_A}  `)).toBeNull()
  })

  it('rejects the wrong length before the request is sent', () => {
    expect(validateSigningKey('c2hvcnQ=')).toMatch(/2604 base64 characters/)
  })

  it('rejects non-base64', () => {
    expect(validateSigningKey('!!!! not base64 at all, but 44 characters !!')).toMatch(/base64/)
  })

  it('asks for a key rather than silently doing nothing when empty', () => {
    expect(validateSigningKey('   ')).toMatch(/Enter a key/)
  })
})

describe('PluginRepositorySigningKeyPanel', () => {
  it('says verification is impossible when no key is configured', () => {
    wrap(<PluginRepositorySigningKeyPanel repo={repo()} onChanged={() => {}} />)

    expect(screen.getByTestId('signing-key-state')).toHaveTextContent('No signing key')
    expect(screen.getByTestId('signing-key-explainer')).toHaveTextContent(/cannot be verified/i)
  })

  it('shows the pinned fingerprint so the operator can compare it', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A, signedByIdentifier: 'reeve' })}
      onChanged={() => {}} />)

    expect(screen.getByTestId('signing-key-state')).toHaveTextContent('Signing key set')
    expect(screen.getByTestId('pinned-fingerprint')).toHaveTextContent(FP_A)
  })

  it('says a pinned key that is not an ML-DSA-65 key verifies nothing, and stays quiet for a usable one', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: 'c2hvcnQ=', publicKeyFingerprint: null })}
      onChanged={() => {}} />)

    expect(screen.getByTestId('pinned-key-unusable')).toHaveTextContent(/not an ML-DSA-65 key/i)
    cleanup()

    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A })}
      onChanged={() => {}} />)

    expect(screen.queryByTestId('pinned-key-unusable')).toBeNull()
  })

  it('accepting a proposal trusts the publisher key globally, not just here', async () => {
    const spy = vi.spyOn(apiClient.pluginTrustedKeys, 'trust').mockResolvedValue({
      id: 'k1',
      publicKeyMlDsa65: KEY_A,
      publicKeyFingerprint: FP_A,
      signedByIdentifier: 'reeve',
      trustedByUserId: 'u',
      trustedAtUtc: '2026-01-01T00:00:00Z',
      note: null,
      isActive: true,
      source: 'db',
    })
    const pinSpy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    const onChanged = vi.fn()
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({
        signingKeyState: 'Proposed',
        proposedPublicKeyMlDsa65: KEY_A,
        proposedPublicKeyFingerprint: FP_A,
        proposedSignedByIdentifier: 'reeve',
      })}
      onChanged={onChanged} />)

    expect(screen.getByTestId('proposed-fingerprint')).toHaveTextContent(FP_A)
    await userEvent.click(screen.getByRole('button', { name: /trust this key/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith({
      publicKeyMlDsa65: KEY_A,
      signedByIdentifier: 'reeve',
    }))
    expect(pinSpy).not.toHaveBeenCalled()
    await waitFor(() => expect(onChanged).toHaveBeenCalled())
  })

  it('stops offering to trust a key that is already trusted', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({
        signingKeyState: 'Proposed',
        proposedPublicKeyMlDsa65: KEY_A,
        proposedPublicKeyFingerprint: FP_A,
        proposedPublicKeyIsTrusted: true,
        activeTrustedKeyCount: 1,
      })}
      onChanged={() => {}} />)

    expect(screen.queryByRole('button', { name: /trust this key/i })).not.toBeInTheDocument()
    expect(screen.getByTestId('signing-key-state')).toHaveTextContent('Trusted publisher key')
  })

  it('does not claim a keyless repository is unverifiable when trusted keys exist', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'NotConfigured', activeTrustedKeyCount: 2 })}
      onChanged={() => {}} />)

    const explainer = screen.getByTestId('signing-key-explainer')
    expect(explainer).not.toHaveTextContent(/cannot be verified/i)
    expect(explainer).toHaveTextContent(/2 trusted publisher keys/i)
  })

  it('says a pinned key excludes the trusted list', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A, activeTrustedKeyCount: 1 })}
      onChanged={() => {}} />)

    expect(screen.getByTestId('signing-key-explainer')).toHaveTextContent(/not consulted for this repository/i)
  })

  it('replacing a pinned key on rotation still writes the repository override', async () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    const onChanged = vi.fn()
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({
        signingKeyState: 'RotationProposed',
        publicKeyMlDsa65: KEY_B,
        publicKeyFingerprint: FP_B,
        proposedPublicKeyMlDsa65: KEY_A,
        proposedPublicKeyFingerprint: FP_A,
        proposedSignedByIdentifier: 'reeve',
      })}
      onChanged={onChanged} />)

    await userEvent.click(screen.getByRole('button', { name: /replace pinned key/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith('repo-1', {
      publicKeyMlDsa65: KEY_A,
      signedByIdentifier: 'reeve',
    }))
    await waitFor(() => expect(onChanged).toHaveBeenCalled())
  })

  it('names the index as the source of a proposal rather than implying Reeve vouches for it', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Proposed', proposedPublicKeyMlDsa65: KEY_A, proposedPublicKeyFingerprint: FP_A })}
      onChanged={() => {}} />)

    expect(screen.getByTestId('signing-key-explainer'))
      .toHaveTextContent(/index that lists this plugin/i)
  })

  it('presents a rotation as a critical choice between two fingerprints, applying neither', async () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({
        signingKeyState: 'RotationProposed',
        publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A,
        proposedPublicKeyMlDsa65: KEY_B, proposedPublicKeyFingerprint: FP_B,
        proposedSignedByIdentifier: 'reeve',
      })}
      onChanged={() => {}} />)

    const alert = screen.getByTestId('signing-key-rotation-alert')
    expect(alert).toHaveTextContent(FP_A)
    expect(alert).toHaveTextContent(FP_B)
    expect(spy).not.toHaveBeenCalled()

    await userEvent.click(screen.getByRole('button', { name: /replace pinned key/i }))
    await waitFor(() => expect(spy).toHaveBeenCalledWith('repo-1', {
      publicKeyMlDsa65: KEY_B,
      signedByIdentifier: 'reeve',
    }))
  })

  it('blocks a malformed manual key without calling the API', async () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    wrap(<PluginRepositorySigningKeyPanel repo={repo()} onChanged={() => {}} />)

    await userEvent.type(screen.getByLabelText(/public key/i), 'too-short')
    await userEvent.click(screen.getByRole('button', { name: /^save key$/i }))

    expect(await screen.findByText(/2604 base64 characters/)).toBeInTheDocument()
    expect(spy).not.toHaveBeenCalled()
  })

  it('submits a valid manual key', async () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    wrap(<PluginRepositorySigningKeyPanel repo={repo()} onChanged={() => {}} />)

    await userEvent.click(screen.getByLabelText(/public key/i))
    await userEvent.paste(KEY_A)
    await userEvent.type(screen.getByLabelText(/signed by/i), 'reeve')
    await userEvent.click(screen.getByRole('button', { name: /^save key$/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith('repo-1', {
      publicKeyMlDsa65: KEY_A,
      signedByIdentifier: 'reeve',
    }))
  })

  it('clears the key by sending nulls', async () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A })}
      onChanged={() => {}} />)

    await userEvent.click(screen.getByRole('button', { name: /clear key/i }))

    await waitFor(() => expect(spy).toHaveBeenCalledWith('repo-1', {
      publicKeyMlDsa65: null,
      signedByIdentifier: null,
    }))
  })

  it('warns that clearing turns verification off', () => {
    wrap(<PluginRepositorySigningKeyPanel
      repo={repo({ signingKeyState: 'Pinned', publicKeyMlDsa65: KEY_A, publicKeyFingerprint: FP_A })}
      onChanged={() => {}} />)

    expect(screen.getByTestId('clear-key-warning')).toHaveTextContent(/stop being verified/i)
  })

  it('hides every write action from an operator without integrations.manage', () => {
    wrap(<PluginRepositorySigningKeyPanel repo={repo()} onChanged={() => {}} canManage={false} />)

    expect(screen.queryByRole('button', { name: /save key/i })).not.toBeInTheDocument()
    expect(screen.getByTestId('signing-key-state')).toBeInTheDocument()
  })

  it('keeps the key visible and disables saving, clearing and replacing with the notice while custom repositories is off', () => {
    const spy = vi.spyOn(apiClient.pluginRepositories, 'setSigningKey').mockResolvedValue(repo())
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], customRepositories: false }),
    })

    try {
      wrap(<PluginRepositorySigningKeyPanel
        repo={repo({
          signingKeyState: 'RotationProposed',
          publicKeyMlDsa65: KEY_A,
          publicKeyFingerprint: FP_A,
          proposedPublicKeyMlDsa65: KEY_B,
          proposedPublicKeyFingerprint: FP_B,
        })}
        onChanged={() => {}} />)

      expect(screen.getByTestId('pinned-fingerprint')).toHaveTextContent(FP_A)
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /^save key$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /clear key/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /replace pinned key/i })).toBeDisabled()
      expect(spy).not.toHaveBeenCalled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
