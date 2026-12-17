import { describe, expect, it } from 'vitest'

import {
  SECRET_MASK,
  buildDockerEntry,
  buildKubernetesEntry,
  buildManualEntry,
  buildProviderEntry,
  buildSelection,
  draftFromSettings,
  extractSettingsRefusal,
  extractSettingsValidationError,
  registryCredentialsAreValid,
  validateRegistryCredentials,
  type SettingsDraft,
} from './settingsDraft'
import { ApiError } from '../../../lib/http'
import type { WorkloadOrchestratorSettingsWritable } from '../../../contracts/workloadContracts'

function draftWithCredential(cred: SettingsDraft['docker']['registryCredentials'][number]): SettingsDraft {
  return {
    provider: 'docker',
    allowUnpinnedImages: false,
    kubernetes: {
      namespace: 'reeve',
      connectionMode: 'inCluster',
      kubeconfig: '',
      kubeconfigMasked: false,
      kubeconfigContext: '',
      defaultStorageClassName: '',
      imagePullSecretName: '',
      allowUnsupportedOverrides: false,
      gatewayUrl: '',
    },
    docker: {
      socketUri: '',
      networkName: '',
      volumeNamePrefix: '',
      gatewayUrl: '',
      registryCredentials: [cred],
    },
    manual: { externalGatewayUrl: '' },
    mirrors: [],
  }
}

describe('settingsDraft — unpinned images', () => {
  it('draftFromSettings reads an unset allowUnpinnedImages as on', () => {
    expect(draftFromSettings({ provider: 'docker' }).allowUnpinnedImages).toBe(true)
  })

  it('draftFromSettings keeps an explicit false off', () => {
    expect(draftFromSettings({ provider: 'docker', allowUnpinnedImages: false }).allowUnpinnedImages).toBe(false)
  })
})

describe('settingsDraft — blanked-credential save-path', () => {
  it('draftFromSettings renders a rotation-blanked stored secret UN-masked', () => {
    const settings: WorkloadOrchestratorSettingsWritable = {
      provider: 'docker',
      providers: {
        docker: { registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '' }] },
      },
    }

    const draft = draftFromSettings(settings)
    const cred = draft.docker.registryCredentials[0]

    expect(cred.tokenMasked).toBe(false)
    expect(cred.token).toBe('')
    expect(cred.serverMask).toBeUndefined()
  })

  it('validateRegistryCredentials flags a row with a host/username but a blanked token', () => {
    const draft = draftWithCredential({ hostPattern: 'ghcr.io', username: 'bot', token: '', tokenMasked: false })

    const errors = validateRegistryCredentials(draft)

    expect(errors.has(0)).toBe(true)
    expect(errors.get(0)).toMatch(/enter a token or remove/i)
    expect(registryCredentialsAreValid(draft)).toBe(false)
  })

  it('buildDockerEntry NEVER posts an empty token for a blanked-but-non-blank row', () => {
    const draft = draftWithCredential({ hostPattern: 'ghcr.io', username: 'bot', token: '', tokenMasked: false })

    const wire = buildDockerEntry(draft)

    expect(wire.registryCredentials).toHaveLength(0)
  })

  it('buildDockerEntry drops a fully-empty credential row', () => {
    const draft = draftWithCredential({ hostPattern: '', username: '', token: '', tokenMasked: false })

    const wire = buildDockerEntry(draft)

    expect(wire.registryCredentials).toHaveLength(0)
    expect(registryCredentialsAreValid(draft)).toBe(true)
  })

  it('buildDockerEntry echoes the server mask for an untouched masked token (preserve-on-save)', () => {
    const settings: WorkloadOrchestratorSettingsWritable = {
      provider: 'docker',
      providers: {
        docker: { registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '__stored_mask__' }] },
      },
    }
    const draft = draftFromSettings(settings)

    const wire = buildDockerEntry(draft)

    expect((wire.registryCredentials as { token: string }[])[0].token).toBe('__stored_mask__')
  })

  it('buildDockerEntry sends a freshly-typed token verbatim', () => {
    const draft = draftWithCredential({ hostPattern: 'ghcr.io', username: 'bot', token: 'ghp_new', tokenMasked: false })

    const wire = buildDockerEntry(draft)

    expect((wire.registryCredentials as { token: string }[])[0].token).toBe('ghp_new')
    expect(registryCredentialsAreValid(draft)).toBe(true)
  })

  it('a masked untouched credential renders our canonical display mask but round-trips the server mask', () => {
    const settings: WorkloadOrchestratorSettingsWritable = {
      provider: 'docker',
      providers: {
        docker: { registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '__stored_mask__' }] },
      },
    }
    const draft = draftFromSettings(settings)

    expect(draft.docker.registryCredentials[0].token).toBe(SECRET_MASK)
    expect(draft.docker.registryCredentials[0].tokenMasked).toBe(true)
    expect((buildDockerEntry(draft).registryCredentials as { token: string }[])[0].token).toBe('__stored_mask__')
  })
})

describe('settingsDraft — the gateway URLs ride inside their provider entry', () => {
  const loaded = (): SettingsDraft =>
    draftFromSettings({
      provider: 'docker',
      providers: {
        docker: { gatewayUrl: 'ws://10.0.0.5:5000' },
        manual: { externalGatewayUrl: 'wss://reeve.example' },
      },
    })

  it('renders an unset URL blank and a set one verbatim', () => {
    const draft = loaded()

    expect(draft.docker.gatewayUrl).toBe('ws://10.0.0.5:5000')
    expect(draft.kubernetes.gatewayUrl).toBe('')
    expect(draft.manual.externalGatewayUrl).toBe('wss://reeve.example')
  })

  it('trims a set URL and lowers a blank one to an explicit null, so a cleared field is cleared', () => {
    const draft = loaded()
    draft.docker.gatewayUrl = '  ws://gw  '
    draft.kubernetes.gatewayUrl = '   '
    draft.manual.externalGatewayUrl = ''

    expect(buildDockerEntry(draft).gatewayUrl).toBe('ws://gw')
    expect(buildKubernetesEntry(draft).gatewayUrl).toBeNull()
    expect(buildManualEntry(draft)).toEqual({ externalGatewayUrl: null })
  })

  it('builds the entry of the provider asked for and nothing for a package provider', () => {
    const draft = loaded()

    expect(buildProviderEntry('docker', draft)).toEqual(buildDockerEntry(draft))
    expect(buildProviderEntry('kubernetes', draft)).toEqual(buildKubernetesEntry(draft))
    expect(buildProviderEntry('manual', draft)).toEqual(buildManualEntry(draft))
    expect(buildProviderEntry('nomad' as never, draft)).toBeNull()
  })
})

describe('settingsDraft — the selection carries only its own keys', () => {
  it('holds the provider, unpinned images and mirrors, and no provider entry', () => {
    const draft = draftFromSettings({
      provider: 'docker',
      allowUnpinnedImages: true,
      mirrors: [{ matchRegistry: 'docker.io', mirrorRegistry: 'mirror.internal' }],
      providers: { docker: { socketUri: 'unix:///var/run/docker.sock' } },
    })

    expect(buildSelection(draft)).toEqual({
      provider: 'docker',
      allowUnpinnedImages: true,
      mirrors: [{ matchRegistry: 'docker.io', mirrorRegistry: 'mirror.internal' }],
    })
  })

  it('sends a null provider for auto-detect and drops a half-empty mirror row', () => {
    const draft = draftFromSettings({ provider: null })
    draft.mirrors = [{ matchRegistry: '', mirrorRegistry: '' }]

    expect(buildSelection(draft).provider).toBeNull()
    expect(buildSelection(draft).mirrors).toEqual([])
  })

})

describe('settingsDraft — extractSettingsRefusal', () => {
  it('parses a 409 in-use body into its entries', () => {
    const refusal = extractSettingsRefusal(
      new ApiError('refused', 409, undefined, {
        code: 'provider_in_use',
        message: 'The kubernetes entry is in use.',
        currentProvider: null,
        requestedProvider: null,
        blockingInstances: [],
        entries: [{ provider: 'kubernetes', reason: 'one instance', instances: [], volumes: [] }],
      }),
    )

    expect(refusal?.code).toBe('provider_in_use')
    expect(refusal?.entries[0].provider).toBe('kubernetes')
    expect(refusal?.blockingInstances).toEqual([])
  })

  it('returns null for another status, an unknown code or no body', () => {
    expect(extractSettingsRefusal(new ApiError('x', 500, undefined, { code: 'provider_in_use', message: 'm' }))).toBeNull()
    expect(extractSettingsRefusal(new ApiError('x', 409, undefined, { code: 'other', message: 'm' }))).toBeNull()
    expect(extractSettingsRefusal(new ApiError('x', 409))).toBeNull()
    expect(extractSettingsRefusal(new Error('x'))).toBeNull()
  })
})

describe('settingsDraft — remote-cluster kubeconfig', () => {
  it('draftFromSettings defaults connectionMode to inCluster when absent', () => {
    const draft = draftFromSettings({ provider: 'kubernetes', providers: { kubernetes: { namespace: 'reeve' } } })

    expect(draft.kubernetes.connectionMode).toBe('inCluster')
    expect(draft.kubernetes.kubeconfig).toBe('')
    expect(draft.kubernetes.kubeconfigMasked).toBe(false)
    expect(draft.kubernetes.kubeconfigContext).toBe('')
  })

  it('draftFromSettings masks a stored kubeconfig and reads the mode + context (secret display, mirrors the token)', () => {
    const settings: WorkloadOrchestratorSettingsWritable = {
      provider: 'kubernetes',
      providers: {
        kubernetes: {
          connectionMode: 'remoteKubeconfig',
          kubeconfig: '***',
          kubeconfigContext: 'prod-cluster',
        },
      },
    }

    const draft = draftFromSettings(settings)

    expect(draft.kubernetes.kubeconfig).toBe(SECRET_MASK)
    expect(draft.kubernetes.kubeconfigMasked).toBe(true)
    expect(draft.kubernetes.kubeconfigServerMask).toBe('***')
    expect(draft.kubernetes.connectionMode).toBe('remoteKubeconfig')
    expect(draft.kubernetes.kubeconfigContext).toBe('prod-cluster')
  })

  it('draftFromSettings renders a blanked (key-rotation-emptied) stored kubeconfig UN-masked', () => {
    const draft = draftFromSettings({
      provider: 'kubernetes',
      providers: {
        kubernetes: { connectionMode: 'remoteKubeconfig', kubeconfig: '' },
      },
    })

    expect(draft.kubernetes.kubeconfigMasked).toBe(false)
    expect(draft.kubernetes.kubeconfig).toBe('')
    expect(draft.kubernetes.kubeconfigServerMask).toBeUndefined()
  })

  it('buildKubernetesEntry always sends connectionMode', () => {
    const draft = draftFromSettings({ provider: 'kubernetes', providers: { kubernetes: { connectionMode: 'remoteKubeconfig', kubeconfig: '***' } } })

    expect(buildKubernetesEntry(draft).connectionMode).toBe('remoteKubeconfig')
  })

  it('buildKubernetesEntry does NOT send a remote kubeconfig/context when the mode is inCluster', () => {
    const draft = draftFromSettings({ provider: 'kubernetes', providers: { kubernetes: { namespace: 'reeve' } } })
    draft.kubernetes.connectionMode = 'inCluster'
    draft.kubernetes.kubeconfig = 'apiVersion: v1\nkind: Config'
    draft.kubernetes.kubeconfigMasked = false
    draft.kubernetes.kubeconfigContext = 'ctx'

    const wire = buildKubernetesEntry(draft)

    expect(wire.kubeconfig).toBeNull()
    expect(wire.kubeconfigContext).toBeNull()
  })

  it('buildKubernetesEntry echoes the server mask for an untouched kubeconfig (preserve-on-save)', () => {
    const draft = draftFromSettings({
      provider: 'kubernetes',
      providers: {
        kubernetes: { connectionMode: 'remoteKubeconfig', kubeconfig: '__stored_kubeconfig_mask__', kubeconfigContext: 'prod' },
      },
    })

    const wire = buildKubernetesEntry(draft)

    expect(wire.kubeconfig).toBe('__stored_kubeconfig_mask__')
    expect(wire.kubeconfigContext).toBe('prod')
  })

  it('buildKubernetesEntry sends a freshly-typed kubeconfig verbatim', () => {
    const draft = draftFromSettings({
      provider: 'kubernetes',
      providers: {
        kubernetes: { connectionMode: 'remoteKubeconfig', kubeconfig: '***' },
      },
    })
    draft.kubernetes.kubeconfig = 'apiVersion: v1\nkind: Config\ncurrent-context: prod'
    draft.kubernetes.kubeconfigMasked = false

    const wire = buildKubernetesEntry(draft)

    expect(wire.kubeconfig).toBe('apiVersion: v1\nkind: Config\ncurrent-context: prod')
  })

  it('buildKubernetesEntry maps a blank remote kubeconfig/context to null (backend 400s empty — surfaced at the field)', () => {
    const draft = draftFromSettings({ provider: 'kubernetes', providers: { kubernetes: { connectionMode: 'remoteKubeconfig' } } })

    const wire = buildKubernetesEntry(draft)

    expect(wire.kubeconfig).toBeNull()
    expect(wire.kubeconfigContext).toBeNull()
  })

  it('extractSettingsValidationError returns the message for a 400 ApiError and null otherwise', () => {
    expect(extractSettingsValidationError(new ApiError('kubeconfig references a file path', 400))).toBe(
      'kubeconfig references a file path',
    )
    expect(extractSettingsValidationError(new ApiError('conflict', 409))).toBeNull()
    expect(extractSettingsValidationError(new ApiError('boom', 500))).toBeNull()
    expect(extractSettingsValidationError(new Error('network'))).toBeNull()
    expect(extractSettingsValidationError(null)).toBeNull()
  })
})

describe('settingsDraft — registry credential round trip', () => {
  it('the registry-credential authType survives a save round-trip (same closed-literal drop class)', () => {
    const draft = draftFromSettings({
      provider: 'docker',
      providers: {
        docker: { registryCredentials: [{ hostPattern: 'ghcr.io', username: 'bot', token: '***', authType: 'bearer' }] },
      },
    })

    expect((buildDockerEntry(draft).registryCredentials as { authType: string }[])[0].authType).toBe('bearer')
  })
})
