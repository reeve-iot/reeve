import { describe, expect, it } from 'vitest'
import { oidcCallbackResponseSchema } from './authContracts'

const user = {
  id: '00000000-0000-0000-0000-000000000001',
  userName: 'resident',
  displayName: 'Resident',
  email: 'resident@example.com',
  mustChangePassword: false,
  roles: ['Household Member'],
  permissions: ['rooms.view'],
}

describe('oidcCallbackResponseSchema', () => {
  it('parses the session body the backend sends when no second factor is enrolled', () => {
    const parsed = oidcCallbackResponseSchema.parse({
      user,
      userLinked: true,
      userCreated: false,
      oidcProviderId: '00000000-0000-0000-0000-0000000000aa',
      idpRefreshToken: 'refresh-token',
      idpAccessTokenExpiresAt: '2026-08-06T12:00:00+00:00',
      totpChallengeToken: null,
      availableMethods: null,
    })

    expect(parsed.requires2Fa).not.toBe(true)
    expect(parsed).toMatchObject({ userLinked: true, userCreated: false })
  })

  it('parses the requires2Fa body, keeping the challenge token and the enrolled methods', () => {
    const parsed = oidcCallbackResponseSchema.parse({
      requiresPasswordChange: false,
      requires2Fa: true,
      challengeToken: 'oidc-challenge-token-abc123',
      user: null,
      availableMethods: ['totp', 'backup_code'],
    })

    expect(parsed.requires2Fa).toBe(true)
    if (parsed.requires2Fa !== true) {
      throw new Error('the requires2Fa body did not parse as the requires2Fa member')
    }
    expect(parsed.challengeToken).toBe('oidc-challenge-token-abc123')
    expect(parsed.availableMethods).toEqual(['totp', 'backup_code'])
  })

  it('still rejects a body that is neither shape', () => {
    expect(() => oidcCallbackResponseSchema.parse({ userLinked: true, userCreated: false })).toThrow()
    expect(() => oidcCallbackResponseSchema.parse({ requires2Fa: true, user: null })).toThrow()
  })
})
