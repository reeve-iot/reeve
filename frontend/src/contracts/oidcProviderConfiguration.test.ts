import { describe, expect, it } from 'vitest'
import { oidcProviderConfigurationResponseSchema } from './generated/plugins'

const provider = {
  id: '00000000-0000-0000-0000-0000000000aa',
  name: 'Authentik',
  issuer: 'https://auth.local/application/o/reeve/',
  metadataAddress: '',
  authorizationEndpoint: 'https://auth.local/application/o/authorize/',
  tokenEndpoint: 'https://auth.local/application/o/token/',
  clientId: 'reeve-web',
  scope: 'openid profile email',
  callbackPath: '/oidc/callback',
  autoProvisionUsers: true,
  hasClientSecret: true,
  clientSecretManagedByDeployment: false,
  useIdpRoles: false,
  rolesClaimName: null,
  trustEmailForLinking: false,
}

describe('oidcProviderConfigurationSchema', () => {
  it('reads a provider from a backend that omits skipTwoFactor as not skipping', () => {
    const parsed = oidcProviderConfigurationResponseSchema.parse(provider)

    expect(parsed.skipTwoFactor).toBe(false)
  })

  it('carries skipTwoFactor through when the backend sends it enabled', () => {
    const parsed = oidcProviderConfigurationResponseSchema.parse({ ...provider, skipTwoFactor: true })

    expect(parsed.skipTwoFactor).toBe(true)
  })
})
