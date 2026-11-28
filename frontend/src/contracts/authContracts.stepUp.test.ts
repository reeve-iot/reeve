import { describe, expect, it } from 'vitest'
import { loginResponseSchema, stepUpBeginResponseSchema } from './generated/identity'

describe('step-up and backup-code regeneration contracts', () => {
  it('exposes lowBackupCodes on the login response', () => {
    const parsed = loginResponseSchema.parse({
      requiresPasswordChange: false,
      user: null,
      lowBackupCodes: true,
    })

    expect(parsed.lowBackupCodes).toBe(true)
  })

  it('defaults lowBackupCodes to false for a backend that omits it', () => {
    const parsed = loginResponseSchema.parse({ requiresPasswordChange: false, user: null })

    expect(parsed.lowBackupCodes).toBe(false)
  })

  it('parses a step-up begin response', () => {
    const parsed = stepUpBeginResponseSchema.parse({
      challengeToken: 'tok',
      availableMethods: ['totp', 'backup_code'],
    })

    expect(parsed.availableMethods).toEqual(['totp', 'backup_code'])
  })
})
